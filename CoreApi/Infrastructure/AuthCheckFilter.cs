using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using CoreApi.Common;
using CoreApi.Services;

namespace CoreApi.Infrastructure;

public class AuthCheckFilter : IAsyncAuthorizationFilter
{
    private sealed record AuthCacheEntry(string UserId, string GroupCode, string GroupPosition);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IMemoryCache _cache;
    private readonly AuthOptions _opt;
    private readonly ErrorCodeService _errService;
    private readonly IHostEnvironment _env;
    private readonly ILogger<AuthCheckFilter> _logger;

    public AuthCheckFilter(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AuthOptions> opt,
        ErrorCodeService errService,
        IHostEnvironment env,
        ILogger<AuthCheckFilter> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _opt = opt.Value;
        _errService = errService;
        _env = env;
        _logger = logger;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (HttpMethods.IsOptions(context.HttpContext.Request.Method))
            return;

        var path = context.HttpContext.Request.Path.Value ?? "";

        // Swagger 경로 예외는 Development 환경에서만 허용
        if (_env.IsDevelopment() &&
            (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
             path.StartsWith("/APIs/t/swagger", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
            return;

        // 운영 환경 오설정 방어: Development 환경 외에는 DisableAuth=true 무시 (Fail-Closed)
        if (_opt.DisableAuth)
        {
            if (_env.IsDevelopment())
                return;

            _logger.LogCritical(
                "Auth:DisableAuth is set to true outside Development environment. Ignoring DisableAuth and enforcing token verification. Path={Path}",
                path);
        }

        var ct = context.HttpContext.RequestAborted;

        // 1. 토큰 추출 (.Trim() 없이 원문 그대로 추출 후 공백 포함 시 즉시 401 거부)
        string token = string.Empty;
        if (context.HttpContext.Request.Headers.TryGetValue(_opt.HeaderName, out var extractedToken) &&
            extractedToken.Count > 0 &&
            extractedToken.ToString().Length > 0)
        {
            token = extractedToken.ToString();
        }
        else if (context.HttpContext.Request.Headers.TryGetValue("Authorization", out var authHeader) &&
                 authHeader.Count > 0 &&
                 authHeader.ToString().Length > 0)
        {
            var raw = authHeader.ToString();
            token = raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                ? raw.Substring("Bearer ".Length)
                : raw;
        }

        if (string.IsNullOrEmpty(token))
        {
            _logger.LogWarning("AuthCheck failed: missing token. Path={Path}", path);
            var errText = await _errService.GetErrorTextAsync("401", "인증 토큰이 필요합니다.", ct);
            context.Result = new JsonResult(ApiResponse.Error("401", errText));
            return;
        }

        if (token.Any(char.IsWhiteSpace))
        {
            _logger.LogWarning("AuthCheck failed: token contains whitespace. Path={Path}", path);
            var errText = await _errService.GetErrorTextAsync("401", "유효하지 않은 인증 토큰 형식입니다.", ct);
            context.Result = new JsonResult(ApiResponse.Error("401", errText));
            return;
        }

        // 1-2. 헤더 토큰 간(X-Auth-Token vs Authorization) 및 Cookie['TOKEN'/'X-Auth-Token'] 불일치 검증 (Off / Audit / Enforce)
        if (!SecuritySwitchModes.IsOff(_opt.CookieTokenCheckMode))
        {
            string? secondaryCookieToken = null;
            if (context.HttpContext.Request.Cookies.TryGetValue("TOKEN", out var cToken) && !string.IsNullOrEmpty(cToken))
            {
                secondaryCookieToken = cToken;
            }
            else if (context.HttpContext.Request.Cookies.TryGetValue("X-Auth-Token", out var cXToken) && !string.IsNullOrEmpty(cXToken))
            {
                secondaryCookieToken = cXToken;
            }

            string? bearerToken = null;
            if (context.HttpContext.Request.Headers.TryGetValue("Authorization", out var rawAuth) &&
                rawAuth.Count > 0 &&
                !string.IsNullOrEmpty(rawAuth.ToString()))
            {
                var rawStr = rawAuth.ToString();
                bearerToken = rawStr.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
                    ? rawStr.Substring("Bearer ".Length)
                    : rawStr;
            }

            bool cookieMismatch = !string.IsNullOrEmpty(secondaryCookieToken) &&
                                  !string.Equals(token, secondaryCookieToken, StringComparison.Ordinal);
            bool headerMismatch = !string.IsNullOrEmpty(bearerToken) &&
                                  !string.Equals(token, bearerToken, StringComparison.Ordinal);

            if (cookieMismatch || headerMismatch)
            {
                if (SecuritySwitchModes.IsEnforce(_opt.CookieTokenCheckMode))
                {
                    _logger.LogWarning(
                        "AuthCheck rejected (704): token mismatch (CookieMismatch={CookieMismatch}, HeaderMismatch={HeaderMismatch}). Path={Path}",
                        cookieMismatch, headerMismatch, path);
                    var errText = await _errService.GetErrorTextAsync("704", "인증 토큰 정보가 일치하지 않습니다.", ct);
                    context.Result = new JsonResult(ApiResponse.Error("704", errText));
                    return;
                }

                _logger.LogWarning(
                    "AuthCheck [AUDIT]: token mismatch detected (CookieMismatch={CookieMismatch}, HeaderMismatch={HeaderMismatch}, allowed in Audit mode). Path={Path}",
                    cookieMismatch, headerMismatch, path);
            }
        }

        // 2. 사용자 아이디 추출 (.Trim() 제거 및 공백 문자 포함 시 즉시 401 거부, 바디 버퍼링 크기 상한 보호)
        var maxInspectBytes = Math.Clamp(_opt.MaxBodyInspectBytes, 4_096, 2_097_152);
        var (userId, hasInvalidUserWhitespace) = await ResolveUserIdFromRequestAsync(context, maxInspectBytes);
        if (hasInvalidUserWhitespace || userId.Any(char.IsWhiteSpace))
        {
            _logger.LogWarning("AuthCheck failed: userId contains whitespace. Path={Path}", path);
            var errText = await _errService.GetErrorTextAsync("401", "유효하지 않은 사용자 아이디 형식입니다.", ct);
            context.Result = new JsonResult(ApiResponse.Error("401", errText));
            return;
        }

        // 3. 신뢰 프록시 검증 기반 실제 클라이언트 IP 추출 및 고객 그룹 허용 여부 판단
        var (clientIp, isDirectLoopback) = ResolveClientIp(context.HttpContext);
        var allowCustomerGroup = _opt.AllowCustomerGroup ||
            context.ActionDescriptor.EndpointMetadata.OfType<AllowCustomerGroupAttribute>().Any();

        var baseUrl = ResolveAuthCoreBaseUrl(context.HttpContext, _opt.AuthCoreBaseUrl);

        // 4. 인증 캐시 조회 (AUTH_OK_{token}_{clientIp} 형태 유지 - 대소문자 완전 일치 Ordinal)
        var cacheKey = $"AUTH_OK_{token}_{clientIp}";
        if (_cache.TryGetValue(cacheKey, out AuthCacheEntry? cachedEntry) &&
            cachedEntry != null &&
            !string.IsNullOrWhiteSpace(cachedEntry.UserId) &&
            (string.IsNullOrEmpty(userId) ||
             AuthUserContextExtensions.IsMasterAccount(cachedEntry.UserId, cachedEntry.GroupCode) ||
             string.Equals(userId, cachedEntry.UserId, StringComparison.Ordinal)))
        {
            if (!AuthUserContextExtensions.IsMasterAccount(cachedEntry.UserId, cachedEntry.GroupCode) &&
                AuthUserContextExtensions.IsCustomerGroup(cachedEntry.GroupCode) &&
                !allowCustomerGroup)
            {
                _logger.LogWarning(
                    "AuthCheck forbidden (cached): customer group blocked. Path={Path}, UserId={UserId}, GroupCode={GroupCode}, ClientIp={ClientIp}",
                    path, cachedEntry.UserId, cachedEntry.GroupCode, clientIp);
                var errText = await _errService.GetErrorTextAsync("403", "고객 계정은 해당 기능에 접근할 수 없습니다.", ct);
                context.Result = new JsonResult(ApiResponse.Error("403", errText));
                return;
            }

            SetHttpContextUserItems(context.HttpContext, cachedEntry.UserId, cachedEntry.GroupCode, cachedEntry.GroupPosition, clientIp);
            return;
        }

        // 5. P 서버(/login/token/validate) S2S 토큰 검증 요청
        try
        {
            var client = _httpClientFactory.CreateClient("AuthCore");
            var validateUri = new Uri(new Uri(baseUrl), _opt.ValidatePath.TrimStart('/'));

            using var req = new HttpRequestMessage(HttpMethod.Post, validateUri);
            var jsonContent = JsonSerializer.Serialize(new ValidateRequest { user = userId });
            req.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
            req.Headers.Add(_opt.HeaderName, token);

            // 실제 로컬 루프백 소켓 개발 호출(isDirectLoopback == true)인 경우에만 X-Client-IP 생략.
            // 외부 소켓이 X-Forwarded-For: 127.0.0.1을 위조해 X-Client-IP 전송을 누락시키는 우회 공격 원천 차단.
            if (!string.IsNullOrWhiteSpace(clientIp) &&
                !isDirectLoopback &&
                !string.IsNullOrWhiteSpace(_opt.ClientIpHeaderName))
            {
                req.Headers.Add(_opt.ClientIpHeaderName, clientIp);
            }

            if (!string.IsNullOrWhiteSpace(_opt.InternalKey))
            {
                req.Headers.Add(_opt.InternalKeyHeaderName, _opt.InternalKey);
            }

            using var res = await client.SendAsync(req, ct);
            var resString = await res.Content.ReadAsStringAsync(ct);

            AuthValidationResponse? resModel = null;
            if (!string.IsNullOrWhiteSpace(resString))
            {
                try
                {
                    resModel = JsonSerializer.Deserialize<AuthValidationResponse>(
                        resString,
                        new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                }
                catch
                {
                    // Non-JSON response body from upstream
                }
            }

            if (!res.IsSuccessStatusCode ||
                resModel == null ||
                resModel.success != "777" ||
                resModel.resultjson == null ||
                !resModel.resultjson.valid ||
                string.IsNullOrWhiteSpace(resModel.resultjson.userId))
            {
                var errCode = (!string.IsNullOrWhiteSpace(resModel?.success) && resModel.success != "777")
                    ? resModel.success
                    : (res.StatusCode == HttpStatusCode.Forbidden ? "403" : "401");

                var fallbackMsg = !string.IsNullOrWhiteSpace(resModel?.message)
                    ? resModel.message
                    : "인증 검증 실패: 유효하지 않거나 만료된 인증 토큰입니다.";

                _logger.LogWarning(
                    "AuthCheck failed: rejected by AuthCore. Path={Path}, HttpStatus={StatusCode}, ErrorCode={ErrorCode}, ClientIp={ClientIp}",
                    path, (int)res.StatusCode, errCode, clientIp);

                var errText = await _errService.GetErrorTextAsync(errCode, fallbackMsg, ct);
                context.Result = new JsonResult(ApiResponse.Error(errCode, errText));
                return;
            }

            // IDOR 방어: 요청 Body/Header의 user가 아닌 P 서버가 검증해 반환한 resultjson.userId만 신뢰
            var resolvedUserId = resModel.resultjson.userId;
            var groupCode = resModel.resultjson.groupCode ?? string.Empty;
            var groupPosition = resModel.resultjson.groupPosition ?? string.Empty;

            _cache.Set(
                cacheKey,
                new AuthCacheEntry(resolvedUserId, groupCode, groupPosition),
                TimeSpan.FromSeconds(Math.Max(1, _opt.CacheSeconds)));

            // 6. 계정 유형별 통과 정책
            // - 마스터 계정(groupCode == "12345678" 또는 verified userId == "onmaster"): 전 엔드포인트 허용
            // - 외부 고객 계정(groupCode "99999999%"): 기본 403 차단, [AllowCustomerGroup] 엔드포인트(/theme/get)만 허용
            if (!AuthUserContextExtensions.IsMasterAccount(resolvedUserId, groupCode) &&
                AuthUserContextExtensions.IsCustomerGroup(groupCode) &&
                !allowCustomerGroup)
            {
                _logger.LogWarning(
                    "AuthCheck forbidden: customer group blocked. Path={Path}, UserId={UserId}, GroupCode={GroupCode}, ClientIp={ClientIp}",
                    path, resolvedUserId, groupCode, clientIp);
                var errText = await _errService.GetErrorTextAsync("403", "고객 계정은 해당 기능에 접근할 수 없습니다.", ct);
                context.Result = new JsonResult(ApiResponse.Error("403", errText));
                return;
            }

            SetHttpContextUserItems(context.HttpContext, resolvedUserId, groupCode, groupPosition, clientIp);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "AuthCheck exception on path={Path}", path);
            var errText = await _errService.GetErrorTextAsync("500", "인증 서비스 연동 중 오류가 발생했습니다.", ct);
            context.Result = new JsonResult(ApiResponse.Error("500", errText));
        }
    }

    private static bool IsLoopbackIp(string? ip)
    {
        if (string.IsNullOrWhiteSpace(ip))
            return false;

        if (ip == "127.0.0.1" || ip == "::1" || ip.Equals("localhost", StringComparison.OrdinalIgnoreCase))
            return true;

        return IPAddress.TryParse(ip, out var parsed) && IPAddress.IsLoopback(parsed);
    }

    private static void SetHttpContextUserItems(
        HttpContext httpContext,
        string userId,
        string groupCode,
        string groupPosition,
        string clientIp)
    {
        httpContext.Items["UserId"] = userId;
        httpContext.Items["GroupCode"] = groupCode;
        httpContext.Items["GroupPosition"] = groupPosition;
        httpContext.Items["IsMasterAccount"] = AuthUserContextExtensions.IsMasterAccount(userId, groupCode);
        httpContext.Items["ClientIp"] = clientIp;
    }

    private static async Task<(string UserId, bool HasInvalidWhitespace)> ResolveUserIdFromRequestAsync(
        AuthorizationFilterContext context,
        int maxInspectBytes)
    {
        string userId = string.Empty;
        bool hasInvalidWhitespace = false;
        var request = context.HttpContext.Request;

        if (HttpMethods.IsPost(request.Method) &&
            (!request.ContentLength.HasValue || request.ContentLength.Value <= maxInspectBytes))
        {
            try
            {
                request.EnableBuffering();
                request.Body.Position = 0;

                // Unbounded ReadToEndAsync 대신 상한 바이트까지만 읽어 대용량 바디 메모리 고갈(DoS) 방지
                var buffer = new byte[maxInspectBytes + 1];
                int totalRead = 0;
                while (totalRead < buffer.Length)
                {
                    int read = await request.Body.ReadAsync(
                        buffer.AsMemory(totalRead, buffer.Length - totalRead),
                        context.HttpContext.RequestAborted);
                    if (read == 0)
                        break;
                    totalRead += read;
                }

                request.Body.Position = 0;

                if (totalRead > 0 && totalRead <= maxInspectBytes)
                {
                    using var doc = JsonDocument.Parse(buffer.AsMemory(0, totalRead));
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var prop in doc.RootElement.EnumerateObject())
                        {
                            if (prop.Name.Equals("user", StringComparison.OrdinalIgnoreCase) &&
                                prop.Value.ValueKind == JsonValueKind.String)
                            {
                                var rawBodyUser = prop.Value.GetString() ?? string.Empty;
                                if (rawBodyUser.Any(char.IsWhiteSpace))
                                {
                                    hasInvalidWhitespace = true;
                                }
                                userId = rawBodyUser;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                if (request.Body.CanSeek)
                {
                    request.Body.Position = 0;
                }
            }
        }

        if (request.Headers.TryGetValue("X-User-Id", out var headerUserId) &&
            headerUserId.Count > 0 &&
            headerUserId.ToString().Length > 0)
        {
            var rawHeaderUser = headerUserId.ToString();
            if (rawHeaderUser.Any(char.IsWhiteSpace))
            {
                hasInvalidWhitespace = true;
            }

            if (string.IsNullOrEmpty(userId))
            {
                userId = rawHeaderUser;
            }
        }

        if (request.Query.TryGetValue("user", out var queryUserId) &&
            queryUserId.Count > 0 &&
            queryUserId.ToString().Length > 0)
        {
            var rawQueryUser = queryUserId.ToString();
            if (rawQueryUser.Any(char.IsWhiteSpace))
            {
                hasInvalidWhitespace = true;
            }

            if (string.IsNullOrEmpty(userId))
            {
                userId = rawQueryUser;
            }
        }

        return (userId, hasInvalidWhitespace);
    }

    private (string ClientIp, bool IsDirectLoopback) ResolveClientIp(HttpContext httpContext)
    {
        var remoteAddr = httpContext.Connection.RemoteIpAddress;
        var socketIp = remoteAddr != null
            ? (remoteAddr.IsIPv4MappedToIPv6 ? remoteAddr.MapToIPv4().ToString() : remoteAddr.ToString())
            : string.Empty;

        var socketIsLoopback = IsLoopbackIp(socketIp);
        var isTrustedProxy = IsTrustedProxyAddress(remoteAddr, _opt.TrustedProxyIps);

        string? forwardedCandidate = ExtractValidForwardedIp(httpContext.Request, allowLoopback: socketIsLoopback);

        if (!string.IsNullOrWhiteSpace(forwardedCandidate))
        {
            if (isTrustedProxy || SecuritySwitchModes.IsOff(_opt.TrustedProxyMode))
            {
                return (forwardedCandidate, socketIsLoopback && IsLoopbackIp(forwardedCandidate));
            }

            if (SecuritySwitchModes.IsEnforce(_opt.TrustedProxyMode))
            {
                _logger.LogWarning(
                    "AuthCheck ignored untrusted X-Forwarded-For/X-Real-IP header. SocketIp={SocketIp}, IgnoredForwardedIp={ForwardedIp}",
                    socketIp, forwardedCandidate);
                return (socketIp, socketIsLoopback);
            }

            _logger.LogWarning(
                "AuthCheck [AUDIT]: untrusted proxy header received from SocketIp={SocketIp}, ForwardedIp={ForwardedIp}",
                socketIp, forwardedCandidate);
            return (forwardedCandidate, false);
        }

        return (socketIp, socketIsLoopback);
    }

    private static string? ExtractValidForwardedIp(HttpRequest request, bool allowLoopback)
    {
        if (request.Headers.TryGetValue("X-Forwarded-For", out var xff) &&
            !string.IsNullOrWhiteSpace(xff.ToString()))
        {
            var segments = xff.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
            foreach (var seg in segments)
            {
                var parsed = TryParseNormalizedIp(seg.Trim());
                if (!string.IsNullOrWhiteSpace(parsed) && (allowLoopback || !IsLoopbackIp(parsed)))
                {
                    return parsed;
                }
            }
        }

        if (request.Headers.TryGetValue("X-Real-IP", out var xRealIp) &&
            !string.IsNullOrWhiteSpace(xRealIp.ToString()))
        {
            var parsed = TryParseNormalizedIp(xRealIp.ToString().Trim());
            if (!string.IsNullOrWhiteSpace(parsed) && (allowLoopback || !IsLoopbackIp(parsed)))
            {
                return parsed;
            }
        }

        return null;
    }

    private static string? TryParseNormalizedIp(string rawIp)
    {
        if (string.IsNullOrWhiteSpace(rawIp))
            return null;

        if (IPAddress.TryParse(rawIp, out var parsedIp))
        {
            return parsedIp.IsIPv4MappedToIPv6
                ? parsedIp.MapToIPv4().ToString()
                : parsedIp.ToString();
        }

        if (IPEndPoint.TryParse(rawIp, out var endpoint))
        {
            return endpoint.Address.IsIPv4MappedToIPv6
                ? endpoint.Address.MapToIPv4().ToString()
                : endpoint.Address.ToString();
        }

        return null;
    }

    private static bool IsTrustedProxyAddress(IPAddress? remoteAddress, string[]? trustedRules)
    {
        if (remoteAddress == null)
            return false;

        var normalizedRemote = remoteAddress.IsIPv4MappedToIPv6
            ? remoteAddress.MapToIPv4()
            : remoteAddress;

        if (IPAddress.IsLoopback(normalizedRemote))
            return true;

        if (trustedRules == null || trustedRules.Length == 0)
            return false;

        foreach (var rule in trustedRules)
        {
            if (string.IsNullOrWhiteSpace(rule))
                continue;

            var trimmed = rule.Trim();
            var slashIdx = trimmed.IndexOf('/');
            if (slashIdx > 0)
            {
                var networkPart = trimmed.Substring(0, slashIdx);
                var prefixPart = trimmed.Substring(slashIdx + 1);
                if (IPAddress.TryParse(networkPart, out var networkIp) &&
                    int.TryParse(prefixPart, out var prefixLength) &&
                    IsInSubnet(normalizedRemote, networkIp, prefixLength))
                {
                    return true;
                }
            }
            else if (IPAddress.TryParse(trimmed, out var exactIp))
            {
                var normalizedExact = exactIp.IsIPv4MappedToIPv6 ? exactIp.MapToIPv4() : exactIp;
                if (normalizedRemote.Equals(normalizedExact))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsInSubnet(IPAddress address, IPAddress network, int prefixLength)
    {
        var normNetwork = network.IsIPv4MappedToIPv6 ? network.MapToIPv4() : network;
        if (address.AddressFamily != normNetwork.AddressFamily)
            return false;

        var addrBytes = address.GetAddressBytes();
        var netBytes = normNetwork.GetAddressBytes();
        var maxBits = addrBytes.Length * 8;
        if (prefixLength < 0 || prefixLength > maxBits)
            return false;

        int fullBytes = prefixLength / 8;
        int remainingBits = prefixLength % 8;

        for (int i = 0; i < fullBytes; i++)
        {
            if (addrBytes[i] != netBytes[i])
                return false;
        }

        if (remainingBits > 0)
        {
            byte mask = (byte)(0xFF << (8 - remainingBits));
            if ((addrBytes[fullBytes] & mask) != (netBytes[fullBytes] & mask))
                return false;
        }

        return true;
    }

    /// <summary>
    /// 인증 서버(P) URL 결정:
    /// 1) IIS 바인딩이 보장하는 request.Host.Host를 최우선 확인하여 외부 요청의 X-Forwarded-Host / Origin / Referer 스푸핑을 통한
    ///    운영(s.hrc.kr) -> 테스트(stest.hrc.kr) 인증 서버 다운그레이드 및 X-Internal-Key 유출을 원천 차단.
    /// 2) 신뢰된 리버스 프록시(TrustedProxy) 뒤에서 내부 호스트로 수신된 경우에 한해 X-Forwarded-Host 보조 확인.
    /// 3) 로컬 루프백 또는 미매칭 시 appsettings의 AuthCoreBaseUrl 및 환경(Production/Development) 기본값 사용.
    /// </summary>
    private string ResolveAuthCoreBaseUrl(HttpContext httpContext, string? configuredBaseUrl)
    {
        var request = httpContext.Request;
        var directHost = ExtractHost(request.Host.Host);

        if (IsProdSurveyonHost(directHost))
        {
            return "https://s.hrc.kr/APIs/p/";
        }

        if (IsTestSurveyonHost(directHost))
        {
            return "https://stest.hrc.kr/APIs/p/";
        }

        // 신뢰 프록시 경유 시에만 X-Forwarded-Host 참조 (Origin / Referer는 클라이언트 임의 조작이 가능하므로 절대 신뢰하지 않음)
        if (IsTrustedProxyAddress(httpContext.Connection.RemoteIpAddress, _opt.TrustedProxyIps))
        {
            var forwardedHost = ExtractHost(request.Headers["X-Forwarded-Host"].ToString());
            if (IsProdSurveyonHost(forwardedHost))
            {
                return "https://s.hrc.kr/APIs/p/";
            }

            if (IsTestSurveyonHost(forwardedHost))
            {
                return "https://stest.hrc.kr/APIs/p/";
            }
        }

        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            return configuredBaseUrl.EndsWith("/") ? configuredBaseUrl : configuredBaseUrl + "/";
        }

        return _env.IsProduction()
            ? "https://s.hrc.kr/APIs/p/"
            : "https://stest.hrc.kr/APIs/p/";
    }

    private static bool IsProdSurveyonHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        (host.Equals("s.hrc.kr", StringComparison.OrdinalIgnoreCase) ||
         host.Equals("scs.hrc.kr", StringComparison.OrdinalIgnoreCase));

    private static bool IsTestSurveyonHost(string? host) =>
        !string.IsNullOrWhiteSpace(host) &&
        (host.Equals("stest.hrc.kr", StringComparison.OrdinalIgnoreCase) ||
         host.Equals("scstest.hrc.kr", StringComparison.OrdinalIgnoreCase));

    private static string ExtractHost(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var firstSegment = raw.Split(',', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        if (Uri.TryCreate(firstSegment, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
        {
            return uri.Host;
        }

        if (firstSegment.StartsWith('['))
        {
            var endBracket = firstSegment.IndexOf(']');
            return endBracket > 1 ? firstSegment.Substring(1, endBracket - 1) : firstSegment;
        }

        var colonIndex = firstSegment.IndexOf(':');
        return colonIndex > 0 ? firstSegment.Substring(0, colonIndex).Trim() : firstSegment;
    }
}
