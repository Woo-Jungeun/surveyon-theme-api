using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi.Models;
using CoreApi.Data;
using CoreApi.Infrastructure;
using CoreApi.Services;

var builder = WebApplication.CreateBuilder(args);

// 1. AppSettings & Security Options binding
builder.Services.Configure<AuthOptions>(builder.Configuration.GetSection("Auth"));
builder.Services.Configure<CorsSecurityOptions>(builder.Configuration.GetSection("Cors"));
builder.Services.Configure<RequestLimitOptions>(builder.Configuration.GetSection("RequestLimits"));

var requestLimits = builder.Configuration.GetSection("RequestLimits").Get<RequestLimitOptions>() ?? new RequestLimitOptions();
var maxBodySize = requestLimits.MaxRequestBodySizeBytes > 0 ? requestLimits.MaxRequestBodySizeBytes : 2_097_152;

// 1-2. Kestrel & IIS Server Hardening (Server 헤더 숨김 및 전역 MaxRequestBodySize 제한)
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = maxBodySize;
});

builder.Services.Configure<IISServerOptions>(options =>
{
    options.MaxRequestBodySize = maxBodySize;
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxBodySize;
});

// 2. Add DbContexts (하드코딩된 내부 DB IP/계정 문자열 제거 -> IConfiguration 일원화)
var pgConn = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(pgConn))
{
    throw new InvalidOperationException("필수 설정 누락: ConnectionStrings:Postgres 연결 문자열이 설정되지 않았습니다.");
}
builder.Services.AddDbContext<AppDbContext>(options => options.UseNpgsql(pgConn));

var hoConn = builder.Configuration.GetConnectionString("PostgresHO");
if (string.IsNullOrWhiteSpace(hoConn))
{
    throw new InvalidOperationException("필수 설정 누락: ConnectionStrings:PostgresHO 연결 문자열이 설정되지 않았습니다.");
}
builder.Services.AddDbContext<PostgresHoDbContext>(options => options.UseNpgsql(hoConn));

// 3. Add MemoryCache & Domain Services
builder.Services.AddMemoryCache();
builder.Services.AddScoped<ErrorCodeService>();
builder.Services.AddScoped<ProjectPermissionService>();

// 4. Configure HttpClient for AuthCore (stest.hrc.kr for Dev vs s.hrc.kr for Prod)
builder.Services.AddHttpClient("AuthCore", (sp, client) =>
{
    var authOpts = sp.GetRequiredService<IOptions<AuthOptions>>().Value;
    var baseUrl = !string.IsNullOrWhiteSpace(authOpts.AuthCoreBaseUrl)
        ? authOpts.AuthCoreBaseUrl
        : (builder.Environment.IsProduction() ? "https://s.hrc.kr/APIs/p/" : "https://stest.hrc.kr/APIs/p/");
    if (!baseUrl.EndsWith("/"))
        baseUrl += "/";
    client.BaseAddress = new Uri(baseUrl);
    client.Timeout = TimeSpan.FromSeconds(10);
});

// 5. Add Controllers, AuthCheckFilter & Standard JSON Model Validation Error Response
builder.Services.AddControllers(options =>
{
    options.Filters.Add<AuthCheckFilter>();
})
.ConfigureApiBehaviorOptions(options =>
{
    // 잘못된 JSON/타입 바인딩 시 내부 .NET 타입명(ValidationProblemDetails) 노출을 막고 표준 HRC JSON 포맷 유지
    options.InvalidModelStateResponseFactory = context =>
    {
        return new OkObjectResult(CoreApi.Common.ApiResponse.Error("400", "요청 데이터 형식이 올바르지 않습니다."));
    };
});

// 6. CORS Policy (무중단 전환용 Cors:EnforceAllowedOrigins 스위치 지원)
var corsOptions = builder.Configuration.GetSection("Cors").Get<CorsSecurityOptions>() ?? new CorsSecurityOptions();
builder.Services.AddCors(options =>
{
    options.AddPolicy("SurveyonCors", policy =>
    {
        if (!builder.Environment.IsDevelopment() &&
            corsOptions.EnforceAllowedOrigins &&
            corsOptions.AllowedOrigins is { Length: > 0 })
        {
            var validOrigins = corsOptions.AllowedOrigins
                .Where(o => !string.IsNullOrWhiteSpace(o))
                .Select(o => o.Trim().TrimEnd('/'))
                .ToArray();

            policy.WithOrigins(validOrigins)
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        }
        else
        {
            policy.AllowAnyOrigin()
                  .AllowAnyHeader()
                  .AllowAnyMethod();
        }
    });
});

// 7. Swagger / OpenAPI Configuration with X-Auth-Token header support
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo { Title = "설문온 브랜드 테마 API (/APIs/t)", Version = "v1" });
    c.AddSecurityDefinition("X-Auth-Token", new OpenApiSecurityScheme
    {
        Description = "HRC Auth Token Header (e.g. X-Auth-Token)",
        Name = "X-Auth-Token",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "ApiKeyScheme"
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        {
            new OpenApiSecurityScheme
            {
                Reference = new OpenApiReference
                {
                    Type = ReferenceType.SecurityScheme,
                    Id = "X-Auth-Token"
                }
            },
            Array.Empty<string>()
        }
    });
});

var app = builder.Build();

// 기동 시 필수 보안 설정 상태 점검 로그
var startupAuthOpts = app.Services.GetRequiredService<IOptions<AuthOptions>>().Value;
if (string.IsNullOrWhiteSpace(startupAuthOpts.InternalKey) ||
    string.Equals(startupAuthOpts.InternalKey, "YOUR_INTERNAL_KEY", StringComparison.OrdinalIgnoreCase))
{
    app.Logger.LogWarning("보안 설정 주의: Auth:InternalKey가 설정되지 않았거나 기본 템플릿 값입니다. P 서버의 X-Client-IP 신뢰 연동이 제한될 수 있습니다.");
}

// 8. Pipeline configuration
app.UsePathBase("/APIs/t");

// 표준 보안 응답 헤더 주입 미들웨어
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var headers = context.Response.Headers;
        headers.TryAdd("X-Content-Type-Options", "nosniff");
        headers.TryAdd("X-Frame-Options", "SAMEORIGIN");
        headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
        headers.Remove("X-Powered-By");
        headers.Remove("Server");
        return Task.CompletedTask;
    });

    await next();
});

app.UseMiddleware<GlobalExceptionMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI(c => c.SwaggerEndpoint("v1/swagger.json", "Surveyon Theme API v1"));
}

app.UseCors("SurveyonCors");
app.UseAuthorization();

// 운영 환경 표준 [AllowAnonymous] /error 예외 응답 창구 (스택트레이스 노출 및 401 오인 방지)
app.Map("/error", async (HttpContext httpContext, ErrorCodeService errService) =>
{
    httpContext.Response.StatusCode = StatusCodes.Status200OK;
    var errText = await errService.GetErrorTextAsync("500", "서버 내부 오류가 발생하였습니다.", httpContext.RequestAborted);
    return Results.Json(CoreApi.Common.ApiResponse.Error("500", errText));
}).AllowAnonymous();

app.MapControllers();

app.Run();
