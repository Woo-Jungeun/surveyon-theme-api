using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using System.Net;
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
    private readonly ILogger<AuthCheckFilter> _logger;

    public AuthCheckFilter(
        IHttpClientFactory httpClientFactory,
        IMemoryCache cache,
        IOptions<AuthOptions> opt,
        ErrorCodeService errService,
        ILogger<AuthCheckFilter> logger)
    {
        _httpClientFactory = httpClientFactory;
        _cache = cache;
        _opt = opt.Value;
        _errService = errService;
        _logger = logger;
    }

    public async Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        if (HttpMethods.IsOptions(context.HttpContext.Request.Method))
            return;

        var path = context.HttpContext.Request.Path.Value ?? "";
        if (path.StartsWith("/swagger", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/APIs/t/swagger", StringComparison.OrdinalIgnoreCase))
            return;

        if (context.ActionDescriptor.EndpointMetadata.OfType<IAllowAnonymous>().Any())
            return;

        if (_opt.DisableAuth)
            return;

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

        // 2. 사용자 아이디 추출 (.Trim() 제거 및 공백 문자 포함 시 즉시 401 거부)
        var (userId, hasInvalidUserWhitespace) = await ResolveUserIdFromRequestAsync(context);
        if (hasInvalidUserWhitespace || userId.Any(char.IsWhiteSpace))
        {
            _logger.LogWarning("AuthCheck failed: userId contains whitespace. Path={Path}", path);
            var errText = await _errService.GetErrorTextAsync("401", "유효하지 않은 사용자 아이디 형식입니다.", ct);
            context.Result = new JsonResult(ApiResponse.Error("401", errText));
            return;
        }

        // 3. 실제 클라이언트 IP 추출 및 엔드포인트별 고객 그룹 허용 여부 판단
        var clientIp = ResolveClientIp(context.HttpContext);
        var allowCustomerGroup = _opt.AllowCustomerGroup ||
            context.ActionDescriptor.EndpointMetadata.OfType<AllowCustomerGroupAttribute>().Any();

        // 4. 인증 캐시 조회 (AUTH_OK_{token}_{clientIp})
        var cacheKey = $"AUTH_OK_{token}_{clientIp}";
        if (_cache.TryGetValue(cacheKey, out AuthCacheEntry? cachedEntry) &&
            cachedEntry != null &&
            !string.IsNullOrWhiteSpace(cachedEntry.UserId) &&
            (string.IsNullOrEmpty(userId) ||
             AuthUserContextExtensions.IsMasterAccount(cachedEntry.UserId, cachedEntry.GroupCode) ||
             string.Equals(userId, cachedEntry.UserId, StringComparison.OrdinalIgnoreCase)))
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
            var baseUrl = ResolveAuthCoreBaseUrl(context.HttpContext.Request, _opt.AuthCoreBaseUrl);
            var client = _httpClientFactory.CreateClient("AuthCore");
            var validateUri = new Uri(new Uri(baseUrl), _opt.ValidatePath.TrimStart('/'));

            using var req = new HttpRequestMessage(HttpMethod.Post, validateUri);
            var jsonContent = JsonSerializer.Serialize(new ValidateRequest { user = userId });
            req.Content = new StringContent(jsonContent, Encoding.UTF8, "application/json");
            req.Headers.Add(_opt.HeaderName, token);

            // 로컬 개발 루프백(127.0.0.1, ::1) 호출 시에는 P 서버 IP 바인딩 불일치 방지를 위해 X-Client-IP 전송 생략
            if (!string.IsNullOrWhiteSpace(clientIp) &&
                !IsLoopbackIp(clientIp) &&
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

    private static async Task<(string UserId, bool HasInvalidWhitespace)> ResolveUserIdFromRequestAsync(AuthorizationFilterContext context)
    {
        string userId = string.Empty;
        bool hasInvalidWhitespace = false;

        if (HttpMethods.IsPost(context.HttpContext.Request.Method))
        {
            try
            {
                context.HttpContext.Request.EnableBuffering();
                context.HttpContext.Request.Body.Position = 0;
                using var reader = new StreamReader(context.HttpContext.Request.Body, Encoding.UTF8, false, 1024, true);
                var body = await reader.ReadToEndAsync(context.HttpContext.RequestAborted);
                context.HttpContext.Request.Body.Position = 0;
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var doc = JsonDocument.Parse(body);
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
                // Ignore JSON parse errors and fallback to X-User-Id header
            }
        }

        if (context.HttpContext.Request.Headers.TryGetValue("X-User-Id", out var headerUserId) &&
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

        return (userId, hasInvalidWhitespace);
    }

    private static string ResolveClientIp(HttpContext httpContext)
    {
        if (httpContext.Request.Headers.TryGetValue("X-Forwarded-For", out var xff) &&
            !string.IsNullOrWhiteSpace(xff.ToString()))
        {
            var firstIp = xff.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries)[0].Trim();
            if (!string.IsNullOrWhiteSpace(firstIp))
            {
                return NormalizeIp(firstIp);
            }
        }

        if (httpContext.Request.Headers.TryGetValue("X-Real-IP", out var xRealIp) &&
            !string.IsNullOrWhiteSpace(xRealIp.ToString()))
        {
            return NormalizeIp(xRealIp.ToString().Trim());
        }

        var remoteIp = httpContext.Connection.RemoteIpAddress;
        if (remoteIp != null)
        {
            return remoteIp.IsIPv4MappedToIPv6
                ? remoteIp.MapToIPv4().ToString()
                : remoteIp.ToString();
        }

        return string.Empty;
    }

    private static string NormalizeIp(string rawIp)
    {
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

        return rawIp;
    }

    private static string ResolveAuthCoreBaseUrl(HttpRequest request, string? configuredBaseUrl)
    {
        var candidates = new[]
        {
            request.Headers["X-Forwarded-Host"].ToString(),
            request.Host.Host,
            request.Headers["Origin"].ToString(),
            request.Headers["Referer"].ToString()
        };

        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var host = ExtractHost(raw);
            if (string.IsNullOrWhiteSpace(host))
                continue;

            if (host.Equals("stest.hrc.kr", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("scstest.hrc.kr", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("::1", StringComparison.OrdinalIgnoreCase))
            {
                return "https://stest.hrc.kr/APIs/p/";
            }

            if (host.Equals("s.hrc.kr", StringComparison.OrdinalIgnoreCase) ||
                host.Equals("scs.hrc.kr", StringComparison.OrdinalIgnoreCase))
            {
                return "https://s.hrc.kr/APIs/p/";
            }
        }

        if (!string.IsNullOrWhiteSpace(configuredBaseUrl))
        {
            return configuredBaseUrl.EndsWith("/") ? configuredBaseUrl : configuredBaseUrl + "/";
        }

        return "https://stest.hrc.kr/APIs/p/";
    }

    private static string ExtractHost(string raw)
    {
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
