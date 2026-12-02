namespace CoreApi.Infrastructure;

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
}

/// <summary>
/// 기본 정책(AllowCustomerGroup = false) 하에서 특정 엔드포인트(예: POST /theme/get)에 한해
/// 검증된 고객 계정(groupCode "99999999%") 접근을 예외 허용하기 위한 어트리뷰트
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false, Inherited = true)]
public sealed class AllowCustomerGroupAttribute : Attribute
{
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
