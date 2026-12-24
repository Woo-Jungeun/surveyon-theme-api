using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using CoreApi.Data;

namespace CoreApi.Services;

/// <summary>
/// PostgresHO (HOpen) pro_permission / project_enter 기반 프로젝트(projectnum) 접근 권한 검증 서비스
/// </summary>
public class ProjectPermissionService
{
    private readonly PostgresHoDbContext _hoDb;
    private readonly AppDbContext _themeDb;
    private readonly IMemoryCache _cache;
    private readonly ILogger<ProjectPermissionService> _logger;

    public ProjectPermissionService(
        PostgresHoDbContext hoDb,
        AppDbContext themeDb,
        IMemoryCache cache,
        ILogger<ProjectPermissionService> logger)
    {
        _hoDb = hoDb;
        _themeDb = themeDb;
        _cache = cache;
        _logger = logger;
    }

    public async Task<(bool Allowed, bool EvaluationFailed)> CheckProjectAccessAsync(
        string projectNum,
        string verifiedUserId,
        bool isMasterAccount,
        bool isCustomerAccount,
        CancellationToken ct = default)
    {
        if (isMasterAccount)
            return (true, false);

        if (string.IsNullOrWhiteSpace(projectNum) || string.IsNullOrWhiteSpace(verifiedUserId))
            return (false, false);

        var normalizedPn = projectNum.Trim();
        var cacheKey = $"PROJ_PERM_{verifiedUserId}_{isCustomerAccount}_{normalizedPn}";
        if (_cache.TryGetValue(cacheKey, out bool cachedAllowed))
        {
            return (cachedAllowed, false);
        }

        try
        {
            // 1. HOpen pro_permission 권한 테이블 조회 (일반 사내직원, 외부허용 사내계정, H-SRT고객 공통)
            var permissions = await _hoDb.ProPermissions
                .AsNoTracking()
                .Where(p => p.ProjectNum == normalizedPn && p.UserId == verifiedUserId)
                .Select(p => new { p.ExpiredDate })
                .ToListAsync(ct);

            var now = DateTime.Now;
            var hasValidPermission = permissions.Any(p => !IsExpired(p.ExpiredDate, now));

            // 2. 고객 계정(99999999%)이 아닌 사내 계정의 경우 프로젝트 생성자(project_enter) 또는 기존 테마 작성자 여부도 함께 인정
            if (!hasValidPermission && !isCustomerAccount)
            {
                hasValidPermission = await _hoDb.ProjectEnters
                    .AsNoTracking()
                    .AnyAsync(p => p.ProjectNum == normalizedPn && p.RegisterUserId == verifiedUserId, ct);

                if (!hasValidPermission)
                {
                    hasValidPermission = await _themeDb.ThemeBrands
                        .AsNoTracking()
                        .AnyAsync(t => t.ProjectNum == normalizedPn &&
                                       (t.CreatedBy == verifiedUserId || t.UpdatedBy == verifiedUserId), ct);
                }
            }

            _cache.Set(cacheKey, hasValidPermission, TimeSpan.FromSeconds(30));
            return (hasValidPermission, false);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to verify project permission in HOpen. ProjectNum={ProjectNum}, UserId={UserId}",
                normalizedPn, verifiedUserId);
            return (false, true);
        }
    }

    private static bool IsExpired(string? rawExpiredDate, DateTime nowLocal)
    {
        if (string.IsNullOrWhiteSpace(rawExpiredDate))
            return false;

        var trimmed = rawExpiredDate.Trim();
        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var parsed))
        {
            // 날짜만 입력된 경우(00:00:00) 해당 일자 종료 시점(23:59:59)까지 유효한 것으로 판정
            if (parsed.TimeOfDay == TimeSpan.Zero && trimmed.Length <= 10)
            {
                parsed = parsed.Date.AddDays(1).AddTicks(-1);
            }
            return parsed < nowLocal;
        }

        return false;
    }
}

