using Microsoft.AspNetCore.Http;

namespace CoreApi.Infrastructure;

public static class SecuritySwitchModes
{
    public const string Off = "Off";
    public const string Audit = "Audit";
    public const string Enforce = "Enforce";

    public static bool IsOff(string? mode) =>
        string.IsNullOrWhiteSpace(mode) ||
        string.Equals(mode.Trim(), Off, StringComparison.OrdinalIgnoreCase);

    public static bool IsEnforce(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) &&
        string.Equals(mode.Trim(), Enforce, StringComparison.OrdinalIgnoreCase);

    public static bool IsAudit(string? mode) =>
        !string.IsNullOrWhiteSpace(mode) &&
        string.Equals(mode.Trim(), Audit, StringComparison.OrdinalIgnoreCase);
}

public class AuthOptions
{
    public string AuthCoreBaseUrl { get; set; } = "";
    public string ValidatePath { get; set; } = "login/token/validate";
    public string HeaderName { get; set; } = "X-Auth-Token";
    public int CacheSeconds { get; set; } = 30;
    public bool DisableAuth { get; set; } = false;
    public string? InternalKey { get; set; }
    public string InternalKeyHeaderName { get; set; } = "X-Internal-Key";
    public string ClientIpHeaderName { get; set; } = "X-Client-IP";
    public bool AllowCustomerGroup { get; set; } = false;

    /// <summary>
    /// AuthCheckFilter가 POST JSON 바디에서 user 필드를 추출할 때 허용하는 최대 검사 바이트 수 (DoS 방어)
    /// </summary>
    public int MaxBodyInspectBytes { get; set; } = 262_144;

    /// <summary>
    /// X-Forwarded-For / X-Real-IP 신뢰 프록시 검증 모드 ("Off" | "Audit" | "Enforce")
    /// </summary>
    public string TrustedProxyMode { get; set; } = SecuritySwitchModes.Enforce;

    /// <summary>
    /// X-Forwarded-For 헤더 전달을 신뢰할 리버스 프록시 IP 또는 CIDR 목록 (IIS 로컬 및 사내 프록시 대역)
    /// </summary>
    public string[] TrustedProxyIps { get; set; } =
    [
        "127.0.0.1",
        "::1",
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16"
    ];

    /// <summary>
    /// 헤더 토큰과 Cookie['TOKEN'] 동시 존재 시 불일치(CSRF) 검증 모드 ("Off" | "Audit" | "Enforce")
    /// </summary>
    public string CookieTokenCheckMode { get; set; } = SecuritySwitchModes.Audit;

    /// <summary>
    /// PostgresHO(HOpen) 기반 projectnum 소속 권한 검증 모드 ("Off" | "Audit" | "Enforce")
    /// </summary>
    public string ProjectPermissionMode { get; set; } = SecuritySwitchModes.Audit;
}

public class CorsSecurityOptions
{
    public bool EnforceAllowedOrigins { get; set; } = false;

    public string[] AllowedOrigins { get; set; } =
    [
        "https://s.hrc.kr",
        "https://scs.hrc.kr",
        "https://stest.hrc.kr",
        "https://scstest.hrc.kr"
    ];
}

public class RequestLimitOptions
{
    /// <summary>
    /// 전역 최대 요청 바디 크기 (기본 2MB - 테마 JSON API 기준 충분한 크기)
    /// </summary>
    public long MaxRequestBodySizeBytes { get; set; } = 2_097_152;
}

/// <summary>
/// 기본 정책(AllowCustomerGroup = false) 하에서 특정 엔드포인트(예: POST /theme/get)에 한해
/// 검증된 고객 계정(groupCode "99999999%") 접근을 예외 허용하기 위한 어트리뷰트
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class AllowCustomerGroupAttribute : Attribute
{
}

/// <summary>
/// HttpContext.Items에 저장된 검증된 사용자 컨텍스트 및 onmaster 마스터 계정 판별 헬퍼
/// </summary>
public static class AuthUserContextExtensions
{
    public const string MasterGroupCode = "12345678";
    public const string MasterUserId = "onmaster";
    public const string CustomerGroupPrefix = "99999999";

    public static string GetVerifiedUserId(this HttpContext? httpContext) =>
        httpContext?.Items.TryGetValue("UserId", out var val) == true && val is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : string.Empty;

    public static string GetVerifiedGroupCode(this HttpContext? httpContext) =>
        httpContext?.Items.TryGetValue("GroupCode", out var val) == true && val is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : string.Empty;

    public static string GetVerifiedGroupPosition(this HttpContext? httpContext) =>
        httpContext?.Items.TryGetValue("GroupPosition", out var val) == true && val is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : string.Empty;

    public static string GetVerifiedClientIp(this HttpContext? httpContext) =>
        httpContext?.Items.TryGetValue("ClientIp", out var val) == true && val is string s && !string.IsNullOrWhiteSpace(s)
            ? s
            : string.Empty;

    public static bool IsMasterAccount(string? verifiedUserId, string? verifiedGroupCode) =>
        string.Equals(verifiedGroupCode, MasterGroupCode, StringComparison.Ordinal) ||
        string.Equals(verifiedUserId, MasterUserId, StringComparison.Ordinal);

    public static bool IsMasterAccount(this HttpContext? httpContext) =>
        IsMasterAccount(httpContext.GetVerifiedUserId(), httpContext.GetVerifiedGroupCode());

    public static bool IsCustomerGroup(string? groupCode) =>
        !string.IsNullOrEmpty(groupCode) &&
        groupCode.StartsWith(CustomerGroupPrefix, StringComparison.Ordinal);

    public static bool IsCustomerAccount(this HttpContext? httpContext) =>
        IsCustomerGroup(httpContext.GetVerifiedGroupCode());
}

public class ValidateRequest
{
    public string user { get; set; } = "";
}

public class AuthValidationResultJson
{
    public bool valid { get; set; }
    public string userId { get; set; } = "";
    public string groupCode { get; set; } = "";
    public string groupPosition { get; set; } = "";
}

public class AuthValidationResponse
{
    public string success { get; set; } = "";
    public string message { get; set; } = "";
    public AuthValidationResultJson? resultjson { get; set; }
}
