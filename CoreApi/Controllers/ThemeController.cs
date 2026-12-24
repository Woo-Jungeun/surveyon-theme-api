using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Text.Json;
using CoreApi.Common;
using CoreApi.Data;
using CoreApi.Data.Entities;
using CoreApi.Infrastructure;
using CoreApi.Services;

namespace CoreApi.Controllers;

/// <summary>
/// H-SRT 고객사 브랜드 테마 설정 API 컨트롤러 (/APIs/t/theme/*)
/// </summary>
[ApiController]
[Route("APIs/t/theme")]
[Route("theme")]
public class ThemeController : ControllerBase
{
    private const string DefaultPrimary = "#2563EB";
    private const string DefaultSecondary = "#3B82F6";
    private const string DefaultSurface = "#EFF6FF";

    private const int MaxProjectNumLength = 50;
    private const int MaxProjectNameLength = 200;
    private const int MaxPresetCodeLength = 50;
    private const int MaxPresetNameLength = 100;
    private const int MaxColorLength = 20;
    private const int MaxPaletteItems = 50;
    private const int MaxPaletteColorLength = 50;
    private const int MaxTableThemeJsonLength = 65_536;
    private const int MaxTableThemeKeys = 200;

    private static readonly string[] ForbiddenCssTokens =
    [
        "<",
        ">",
        "javascript:",
        "vbscript:",
        "expression(",
        "@import",
        "url(",
        "data:text/html"
    ];

    private readonly AppDbContext _db;
    private readonly ProjectPermissionService _permService;
    private readonly AuthOptions _authOptions;
    private readonly IHostEnvironment _env;
    private readonly ILogger<ThemeController> _logger;

    public ThemeController(
        AppDbContext db,
        ProjectPermissionService permService,
        IOptions<AuthOptions> authOptions,
        IHostEnvironment env,
        ILogger<ThemeController> logger)
    {
        _db = db;
        _permService = permService;
        _authOptions = authOptions.Value;
        _env = env;
        _logger = logger;
    }

    /// <summary>
    /// 검증된 마스터 계정 여부 (GroupCode == "12345678" 또는 검증된 UserId == "onmaster")
    /// </summary>
    private bool IsMasterAccount => HttpContext.IsMasterAccount();

    /// <summary>
    /// 1. 프로젝트별 브랜드 테마 조회 (POST /APIs/t/theme/get)
    /// - 화이트라벨 외부 고객 도메인(scs.hrc.kr / scstest.hrc.kr) 접속 시 고객 계정(99999999%)의 단건 조회 예외 허용
    /// </summary>
    [AllowCustomerGroup]
    [HttpPost("get")]
    public async Task<IActionResult> GetProjectTheme([FromBody] ThemeGetRequest? request, CancellationToken ct)
    {
        if (!TryBindVerifiedActor(request?.User, u => { if (request != null) request.User = u; }, out var actorUser))
        {
            return Ok(ApiResponse.Error("401", "인증된 사용자 정보를 확인할 수 없습니다."));
        }

        var projectNum = request?.Projectnum?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(projectNum))
        {
            return Ok(ApiResponse.Ok(new
            {
                projectnum = string.Empty,
                projectname = string.Empty,
                primary = DefaultPrimary,
                secondary = DefaultSecondary,
                surface = DefaultSurface,
                isDefault = true,
                extractedPalette = Array.Empty<string>(),
                tableThemeJson = (Dictionary<string, string>?)null,
                table_theme_json = (Dictionary<string, string>?)null
            }));
        }

        if (projectNum.Length > MaxProjectNumLength)
        {
            return Ok(ApiResponse.Error("400", "프로젝트 번호(projectnum) 형식이 올바르지 않습니다."));
        }

        var accessDenyResult = await VerifyProjectPermissionOrNullAsync(projectNum, actorUser, "theme/get", ct);
        if (accessDenyResult != null)
        {
            return accessDenyResult;
        }

        var entity = await _db.ThemeBrands
            .AsNoTracking()
            .FirstOrDefaultAsync(x => x.ProjectNum == projectNum, ct);

        if (entity == null)
        {
            return Ok(ApiResponse.Ok(new
            {
                projectnum = projectNum,
                projectname = string.Empty,
                primary = DefaultPrimary,
                secondary = DefaultSecondary,
                surface = DefaultSurface,
                isDefault = true,
                extractedPalette = Array.Empty<string>(),
                tableThemeJson = (Dictionary<string, string>?)null,
                table_theme_json = (Dictionary<string, string>?)null
            }));
        }

        var parsedTableTheme = ParseTableTheme(entity.TableThemeJson);

        return Ok(ApiResponse.Ok(new
        {
            projectnum = entity.ProjectNum,
            projectname = entity.ProjectName ?? string.Empty,
            primary = SanitizeColorOrFallback(entity.PrimaryColor, DefaultPrimary),
            secondary = SanitizeColorOrFallback(entity.SecondaryColor, DefaultSecondary),
            surface = SanitizeColorOrFallback(entity.SurfaceColor, DefaultSurface),
            isDefault = entity.IsDefault,
            extractedPalette = ParsePalette(entity.ExtractedPalette),
            tableThemeJson = parsedTableTheme,
            table_theme_json = parsedTableTheme,
            createdBy = entity.CreatedBy,
            updatedBy = entity.UpdatedBy,
            createdAt = entity.CreatedAt,
            updatedAt = entity.UpdatedAt
        }));
    }

    /// <summary>
    /// 2. 프로젝트별 브랜드 테마 저장/초기화 및 이력 기록 (POST /APIs/t/theme/save)
    /// </summary>
    [HttpPost("save")]
    public async Task<IActionResult> SaveProjectTheme([FromBody] ThemeSaveRequest? request, CancellationToken ct)
    {
        if (!TryBindVerifiedActor(request?.User, u => { if (request != null) request.User = u; }, out var actorUser))
        {
            return Ok(ApiResponse.Error("401", "인증된 사용자 정보를 확인할 수 없습니다."));
        }

        var projectNum = request?.Projectnum?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(projectNum))
        {
            return Ok(ApiResponse.Error("400", "프로젝트 번호(projectnum)가 필요합니다."));
        }

        if (projectNum.Length > MaxProjectNumLength || ContainsControlChars(projectNum))
        {
            return Ok(ApiResponse.Error("400", "프로젝트 번호(projectnum) 길이나 형식이 올바르지 않습니다."));
        }

        var projectName = string.IsNullOrWhiteSpace(request?.Projectname) ? null : request!.Projectname!.Trim();
        if (projectName != null && projectName.Length > MaxProjectNameLength)
        {
            return Ok(ApiResponse.Error("400", $"프로젝트명(projectname)은 최대 {MaxProjectNameLength}자까지 입력할 수 있습니다."));
        }

        var accessDenyResult = await VerifyProjectPermissionOrNullAsync(projectNum, actorUser, "theme/save", ct);
        if (accessDenyResult != null)
        {
            return accessDenyResult;
        }

        var isDefault = request?.IsDefault ?? false;

        var primaryColor = isDefault
            ? DefaultPrimary
            : (string.IsNullOrWhiteSpace(request?.Primary) ? DefaultPrimary : request!.Primary!.Trim());

        var secondaryColor = isDefault
            ? DefaultSecondary
            : (string.IsNullOrWhiteSpace(request?.Secondary) ? DefaultSecondary : request!.Secondary!.Trim());

        var surfaceColor = isDefault
            ? DefaultSurface
            : (string.IsNullOrWhiteSpace(request?.Surface) ? DefaultSurface : request!.Surface!.Trim());

        if (!IsValidColorToken(primaryColor, MaxColorLength) ||
            !IsValidColorToken(secondaryColor, MaxColorLength) ||
            !IsValidColorToken(surfaceColor, MaxColorLength))
        {
            return Ok(ApiResponse.Error("400", "유효하지 않은 테마 색상 값입니다."));
        }

        var paletteArray = isDefault
            ? Array.Empty<string>()
            : (request?.ExtractedPalette?
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToArray() ?? Array.Empty<string>());

        if (paletteArray.Length > MaxPaletteItems ||
            paletteArray.Any(c => !IsValidColorToken(c, MaxPaletteColorLength)))
        {
            return Ok(ApiResponse.Error("400", "추출 팔레트(extractedPalette) 개수 또는 색상 형식이 허용 범위를 벗어났습니다."));
        }

        string? tableThemeJson = null;
        if (!isDefault)
        {
            if (!TrySerializeAndValidateTableTheme(
                    request?.TableThemeJson ?? request?.TableThemeJsonSnake,
                    out tableThemeJson,
                    out var tableThemeError))
            {
                return Ok(ApiResponse.Error("400", tableThemeError));
            }
        }

        var paletteJson = JsonSerializer.Serialize(paletteArray);
        var now = DateTime.UtcNow;

        var entity = await _db.ThemeBrands
            .FirstOrDefaultAsync(x => x.ProjectNum == projectNum, ct);

        if (entity == null)
        {
            entity = new ThemeBrand
            {
                ProjectNum = projectNum,
                ProjectName = projectName,
                PrimaryColor = primaryColor,
                SecondaryColor = secondaryColor,
                SurfaceColor = surfaceColor,
                IsDefault = isDefault,
                ExtractedPalette = paletteJson,
                TableThemeJson = tableThemeJson,
                CreatedBy = actorUser,
                UpdatedBy = actorUser,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.ThemeBrands.Add(entity);
        }
        else
        {
            if (projectName != null)
            {
                entity.ProjectName = projectName;
            }
            entity.PrimaryColor = primaryColor;
            entity.SecondaryColor = secondaryColor;
            entity.SurfaceColor = surfaceColor;
            entity.IsDefault = isDefault;
            entity.ExtractedPalette = paletteJson;
            entity.TableThemeJson = tableThemeJson;
            entity.UpdatedBy = actorUser;
            entity.UpdatedAt = now;
        }

        var history = new ThemeHistory
        {
            ProjectNum = projectNum,
            ActionType = isDefault ? "RESET" : "SAVE",
            PrimaryColor = primaryColor,
            SecondaryColor = secondaryColor,
            SurfaceColor = surfaceColor,
            IsDefault = isDefault,
            ExtractedPalette = paletteJson,
            TableThemeJson = tableThemeJson,
            ChangedBy = actorUser,
            ChangedAt = now
        };
        _db.ThemeHistories.Add(history);

        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "BrandTheme saved: ProjectNum={ProjectNum}, Action={Action}, IsDefault={IsDefault}, User={User}",
            projectNum, history.ActionType, isDefault, actorUser);

        var savedTableTheme = ParseTableTheme(entity.TableThemeJson);

        return Ok(ApiResponse.Ok(new
        {
            projectnum = entity.ProjectNum,
            projectname = entity.ProjectName ?? string.Empty,
            primary = entity.PrimaryColor,
            secondary = entity.SecondaryColor,
            surface = entity.SurfaceColor,
            isDefault = entity.IsDefault,
            extractedPalette = paletteArray,
            tableThemeJson = savedTableTheme,
            table_theme_json = savedTableTheme,
            updatedBy = entity.UpdatedBy,
            updatedAt = entity.UpdatedAt
        }, isDefault ? "기본 테마로 초기화되었습니다." : "브랜드 테마가 저장되었습니다."));
    }

    /// <summary>
    /// 3. 고객사 브랜드 프리셋 목록 조회 (POST /APIs/t/theme/presets)
    /// - 기본/시스템 프리셋(is_system, is_default) + 검증된 요청 사용자가 생성한 프리셋(created_by)만 조회
    /// - onmaster 마스터 계정(IsMasterAccount)은 전체 활성 프리셋 조회 허용
    /// </summary>
    [HttpPost("presets")]
    public async Task<IActionResult> GetThemePresets([FromBody] ThemePresetRequest? request, CancellationToken ct)
    {
        if (!TryBindVerifiedActor(request?.User, u => { if (request != null) request.User = u; }, out var actorUser))
        {
            return Ok(ApiResponse.Error("401", "인증된 사용자 정보를 확인할 수 없습니다."));
        }

        var isMaster = IsMasterAccount;

        var list = await _db.ThemePresets
            .AsNoTracking()
            .Where(x => x.UseYn == "Y" && (isMaster || x.IsSystem || x.IsDefault || x.CreatedBy == actorUser))
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.PresetId)
            .ToListAsync(ct);

        var result = list.Select(x =>
        {
            var parsedTableTheme = ParseTableTheme(x.TableThemeJson);
            var safePrimary = SanitizeColorOrFallback(x.PrimaryColor, DefaultPrimary);
            var safeSecondary = SanitizeColorOrFallback(x.SecondaryColor, DefaultSecondary);
            var safeSurface = SanitizeColorOrFallback(x.SurfaceColor, DefaultSurface);
            return new
            {
                preset_id = x.PresetId,
                presetId = x.PresetId,
                preset_code = x.PresetCode,
                code = x.PresetCode,
                preset_name = x.PresetName,
                name = x.PresetName,
                primary_color = safePrimary,
                primary = safePrimary,
                secondary_color = safeSecondary,
                secondary = safeSecondary,
                surface_color = safeSurface,
                surface = safeSurface,
                is_default = x.IsDefault,
                isDefault = x.IsDefault,
                is_system = x.IsSystem,
                isSystem = x.IsSystem,
                sort_order = x.SortOrder,
                sortOrder = x.SortOrder,
                created_by = x.CreatedBy,
                createdBy = x.CreatedBy,
                table_theme_json = parsedTableTheme,
                tableThemeJson = parsedTableTheme
            };
        }).ToList();

        return Ok(ApiResponse.Ok(result));
    }

    /// <summary>
    /// 4. 고객사 커스텀 브랜드 프리셋 추가 (POST /APIs/t/theme/presets/add)
    /// </summary>
    [HttpPost("presets/add")]
    public async Task<IActionResult> AddThemePreset([FromBody] ThemePresetAddRequest? request, CancellationToken ct)
    {
        if (!TryBindVerifiedActor(request?.User, u => { if (request != null) request.User = u; }, out var actorUser))
        {
            return Ok(ApiResponse.Error("401", "인증된 사용자 정보를 확인할 수 없습니다."));
        }

        var presetName = request?.Name?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(presetName))
        {
            return Ok(ApiResponse.Error("400", "프리셋 이름(name)이 필요합니다."));
        }

        if (presetName.Length > MaxPresetNameLength || ContainsControlChars(presetName))
        {
            return Ok(ApiResponse.Error("400", $"프리셋 이름(name)은 최대 {MaxPresetNameLength}자까지 입력할 수 있습니다."));
        }

        var presetCode = !string.IsNullOrWhiteSpace(request?.Code)
            ? request!.Code!.Trim()
            : $"CUSTOM_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";

        if (presetCode.Length > MaxPresetCodeLength || ContainsControlChars(presetCode))
        {
            return Ok(ApiResponse.Error("400", $"프리셋 코드(code)는 최대 {MaxPresetCodeLength}자까지 입력할 수 있습니다."));
        }

        var primaryColor = string.IsNullOrWhiteSpace(request?.Primary) ? DefaultPrimary : request!.Primary!.Trim();
        var secondaryColor = string.IsNullOrWhiteSpace(request?.Secondary) ? DefaultSecondary : request!.Secondary!.Trim();
        var surfaceColor = string.IsNullOrWhiteSpace(request?.Surface) ? DefaultSurface : request!.Surface!.Trim();

        if (!IsValidColorToken(primaryColor, MaxColorLength) ||
            !IsValidColorToken(secondaryColor, MaxColorLength) ||
            !IsValidColorToken(surfaceColor, MaxColorLength))
        {
            return Ok(ApiResponse.Error("400", "유효하지 않은 프리셋 색상 값입니다."));
        }

        if (!TrySerializeAndValidateTableTheme(
                request?.TableThemeJson ?? request?.TableThemeJsonSnake,
                out var tableThemeJson,
                out var tableThemeError))
        {
            return Ok(ApiResponse.Error("400", tableThemeError));
        }

        var now = DateTime.UtcNow;

        var existing = await _db.ThemePresets
            .FirstOrDefaultAsync(x => x.PresetCode == presetCode, ct);

        ThemePreset entity;
        if (existing != null)
        {
            if (existing.IsSystem || existing.IsDefault)
            {
                return Ok(ApiResponse.Error("403", "시스템 기본 프리셋은 수정할 수 없습니다."));
            }

            // B-01 방어: 소프트 삭제(UseYn == 'N') 프리셋 탈취 및 CreatedBy == 'system'/공백 프리셋 임의 수정 차단
            if (!IsOwnPresetOrMaster(existing.CreatedBy, actorUser))
            {
                return Ok(ApiResponse.Error("403", "본인이 생성한 프리셋만 수정할 수 있습니다."));
            }

            existing.PresetName = presetName;
            existing.PrimaryColor = primaryColor;
            existing.SecondaryColor = secondaryColor;
            existing.SurfaceColor = surfaceColor;
            existing.TableThemeJson = tableThemeJson;
            if (string.IsNullOrWhiteSpace(existing.CreatedBy))
            {
                existing.CreatedBy = actorUser;
            }
            existing.UseYn = "Y";
            existing.UpdatedAt = now;
            entity = existing;
        }
        else
        {
            entity = new ThemePreset
            {
                PresetCode = presetCode,
                PresetName = presetName,
                PrimaryColor = primaryColor,
                SecondaryColor = secondaryColor,
                SurfaceColor = surfaceColor,
                IsDefault = false,
                IsSystem = false,
                SortOrder = 100,
                UseYn = "Y",
                TableThemeJson = tableThemeJson,
                CreatedBy = actorUser,
                CreatedAt = now,
                UpdatedAt = now
            };
            _db.ThemePresets.Add(entity);
        }

        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "BrandPreset added: PresetId={PresetId}, Code={Code}, Name={Name}, User={User}",
            entity.PresetId, entity.PresetCode, entity.PresetName, actorUser);

        var parsedTableTheme = ParseTableTheme(entity.TableThemeJson);

        return Ok(ApiResponse.Ok(new
        {
            preset_id = entity.PresetId,
            presetId = entity.PresetId,
            preset_code = entity.PresetCode,
            code = entity.PresetCode,
            preset_name = entity.PresetName,
            name = entity.PresetName,
            primary_color = entity.PrimaryColor,
            primary = entity.PrimaryColor,
            secondary_color = entity.SecondaryColor,
            secondary = entity.SecondaryColor,
            surface_color = entity.SurfaceColor,
            surface = entity.SurfaceColor,
            is_default = entity.IsDefault,
            isDefault = entity.IsDefault,
            is_system = entity.IsSystem,
            isSystem = entity.IsSystem,
            sort_order = entity.SortOrder,
            sortOrder = entity.SortOrder,
            created_by = entity.CreatedBy,
            createdBy = entity.CreatedBy,
            table_theme_json = parsedTableTheme,
            tableThemeJson = parsedTableTheme
        }, "프리셋이 추가되었습니다."));
    }

    /// <summary>
    /// 5. 고객사 커스텀 브랜드 프리셋 삭제 (POST /APIs/t/theme/presets/delete)
    /// </summary>
    [HttpPost("presets/delete")]
    public async Task<IActionResult> DeleteThemePreset([FromBody] ThemePresetDeleteRequest? request, CancellationToken ct)
    {
        if (!TryBindVerifiedActor(request?.User, u => { if (request != null) request.User = u; }, out var actorUser))
        {
            return Ok(ApiResponse.Error("401", "인증된 사용자 정보를 확인할 수 없습니다."));
        }

        var presetId = request?.PresetId ?? 0;
        var presetCode = request?.Code?.Trim() ?? string.Empty;

        if (presetId <= 0 && string.IsNullOrWhiteSpace(presetCode))
        {
            return Ok(ApiResponse.Error("400", "삭제할 프리셋 식별자(presetId 또는 code)가 필요합니다."));
        }

        ThemePreset? entity = null;
        if (presetId > 0)
        {
            entity = await _db.ThemePresets.FirstOrDefaultAsync(x => x.PresetId == presetId, ct);
        }
        if (entity == null && !string.IsNullOrWhiteSpace(presetCode))
        {
            entity = await _db.ThemePresets.FirstOrDefaultAsync(x => x.PresetCode == presetCode, ct);
        }

        if (entity == null)
        {
            return Ok(ApiResponse.Error("404", "삭제할 프리셋을 찾을 수 없습니다."));
        }

        if (entity.IsSystem || entity.IsDefault)
        {
            return Ok(ApiResponse.Error("403", "시스템 기본 프리셋은 삭제할 수 없습니다."));
        }

        // B-01 방어: 본인 생성 프리셋만 삭제 허용 ('system' 또는 공백 소유 프리셋은 마스터만 삭제 가능)
        if (!IsOwnPresetOrMaster(entity.CreatedBy, actorUser))
        {
            return Ok(ApiResponse.Error("403", "본인이 생성한 프리셋만 삭제할 수 있습니다."));
        }

        entity.UseYn = "N";
        entity.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "BrandPreset deleted: PresetId={PresetId}, Code={Code}, User={User}",
            entity.PresetId, entity.PresetCode, actorUser);

        return Ok(ApiResponse.Ok(new
        {
            preset_id = entity.PresetId,
            presetId = entity.PresetId,
            preset_code = entity.PresetCode,
            code = entity.PresetCode
        }, "프리셋이 삭제되었습니다."));
    }

    /// <summary>
    /// 6. 프로젝트별 브랜드 테마 변경 이력 조회 (POST /APIs/t/theme/history)
    /// </summary>
    [HttpPost("history")]
    public async Task<IActionResult> GetThemeHistory([FromBody] ThemeHistoryRequest? request, CancellationToken ct)
    {
        if (!TryBindVerifiedActor(request?.User, u => { if (request != null) request.User = u; }, out var actorUser))
        {
            return Ok(ApiResponse.Error("401", "인증된 사용자 정보를 확인할 수 없습니다."));
        }

        var projectNum = request?.Projectnum?.Trim() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(projectNum))
        {
            return Ok(ApiResponse.Ok(Array.Empty<object>()));
        }

        if (projectNum.Length > MaxProjectNumLength)
        {
            return Ok(ApiResponse.Error("400", "프로젝트 번호(projectnum) 형식이 올바르지 않습니다."));
        }

        var accessDenyResult = await VerifyProjectPermissionOrNullAsync(projectNum, actorUser, "theme/history", ct);
        if (accessDenyResult != null)
        {
            return accessDenyResult;
        }

        var list = await _db.ThemeHistories
            .AsNoTracking()
            .Where(x => x.ProjectNum == projectNum)
            .OrderByDescending(x => x.ChangedAt)
            .Take(20)
            .ToListAsync(ct);

        var result = list.Select(x =>
        {
            var parsedTableTheme = ParseTableTheme(x.TableThemeJson);
            var safePrimary = SanitizeColorOrFallback(x.PrimaryColor, DefaultPrimary);
            var safeSecondary = SanitizeColorOrFallback(x.SecondaryColor, DefaultSecondary);
            var safeSurface = SanitizeColorOrFallback(x.SurfaceColor, DefaultSurface);
            return new
            {
                historyId = x.HistoryId,
                history_id = x.HistoryId,
                projectnum = x.ProjectNum,
                project_num = x.ProjectNum,
                actionType = x.ActionType,
                action_type = x.ActionType,
                primary = safePrimary,
                primary_color = safePrimary,
                secondary = safeSecondary,
                secondary_color = safeSecondary,
                surface = safeSurface,
                surface_color = safeSurface,
                isDefault = x.IsDefault,
                is_default = x.IsDefault,
                extractedPalette = ParsePalette(x.ExtractedPalette),
                table_theme_json = parsedTableTheme,
                tableThemeJson = parsedTableTheme,
                changedBy = x.ChangedBy,
                changed_by = x.ChangedBy,
                changedAt = x.ChangedAt,
                changed_at = x.ChangedAt
            };
        }).ToList();

        return Ok(ApiResponse.Ok(result));
    }

    /// <summary>
    /// IDOR 방어 (제약조건 2):
    /// 프론트가 전송한 기존 DTO(user 필드 포함)는 그대로 수용하고 불일치 시 400 에러로 차단하지 않되,
    /// 서버 내부에서는 P 서버 검증으로 확정된 HttpContext.Items["UserId"]로 DTO.User와 실행 주체(actorUser)를 덮어쓰기(Override).
    /// </summary>
    private bool TryBindVerifiedActor(string? requestUser, Action<string>? overrideDtoUser, out string actorUser)
    {
        var verifiedUser = HttpContext.GetVerifiedUserId();
        if (!string.IsNullOrWhiteSpace(verifiedUser))
        {
            overrideDtoUser?.Invoke(verifiedUser);
            actorUser = verifiedUser;
            return true;
        }

        // 오직 Development 환경에서 DisableAuth=true인 로컬 개발 모드에 한해서만 요청 파라미터 폴백 허용
        if (_env.IsDevelopment() && _authOptions.DisableAuth)
        {
            if (!string.IsNullOrWhiteSpace(requestUser))
            {
                actorUser = requestUser.Trim();
                overrideDtoUser?.Invoke(actorUser);
                return true;
            }

            if (Request.Headers.TryGetValue("X-User-Id", out var headerUser) &&
                !string.IsNullOrWhiteSpace(headerUser.ToString()))
            {
                actorUser = headerUser.ToString().Trim();
                overrideDtoUser?.Invoke(actorUser);
                return true;
            }

            actorUser = "dev-local";
            overrideDtoUser?.Invoke(actorUser);
            return true;
        }

        actorUser = string.Empty;
        return false;
    }

    private bool IsOwnPresetOrMaster(string? createdBy, string actorUser)
    {
        if (IsMasterAccount)
            return true;

        if (string.IsNullOrWhiteSpace(createdBy) ||
            string.Equals(createdBy, "system", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return string.Equals(createdBy, actorUser, StringComparison.Ordinal);
    }

    private async Task<IActionResult?> VerifyProjectPermissionOrNullAsync(
        string projectNum,
        string actorUser,
        string endpointName,
        CancellationToken ct)
    {
        var mode = _authOptions.ProjectPermissionMode;
        if (SecuritySwitchModes.IsOff(mode) || IsMasterAccount)
        {
            return null;
        }

        var isCustomer = HttpContext.IsCustomerAccount();
        var (allowed, evalFailed) = await _permService.CheckProjectAccessAsync(
            projectNum,
            actorUser,
            IsMasterAccount,
            isCustomer,
            ct);

        if (allowed)
        {
            return null;
        }

        if (SecuritySwitchModes.IsEnforce(mode))
        {
            _logger.LogWarning(
                "ProjectPermission [ENFORCE] blocked: Endpoint={Endpoint}, ProjectNum={ProjectNum}, User={User}, IsCustomer={IsCustomer}, EvalFailed={EvalFailed}",
                endpointName, projectNum, actorUser, isCustomer, evalFailed);
            return Ok(ApiResponse.Error("403", "해당 프로젝트에 대한 접근 권한이 없습니다."));
        }

        _logger.LogWarning(
            "ProjectPermission [AUDIT] unverified project access (allowed in Audit mode): Endpoint={Endpoint}, ProjectNum={ProjectNum}, User={User}, IsCustomer={IsCustomer}, EvalFailed={EvalFailed}",
            endpointName, projectNum, actorUser, isCustomer, evalFailed);
        return null;
    }

    private static bool ContainsControlChars(string value) =>
        value.Any(c => char.IsControl(c));

    private static bool ContainsForbiddenCssToken(string value)
    {
        foreach (var token in ForbiddenCssTokens)
        {
            if (value.Contains(token, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsValidColorToken(string? color, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(color) || color.Length > maxLength)
            return false;

        if (ContainsControlChars(color) || ContainsForbiddenCssToken(color))
            return false;

        // 색상 토큰 내 스타일 속성 탈출 문자 차단
        if (color.IndexOfAny([';', '{', '}', '"', '\'', '\\']) >= 0)
            return false;

        return true;
    }

    private static bool TrySerializeAndValidateTableTheme(
        JsonElement? element,
        out string? normalizedJson,
        out string errorMessage)
    {
        normalizedJson = null;
        errorMessage = string.Empty;

        if (element == null ||
            element.Value.ValueKind == JsonValueKind.Undefined ||
            element.Value.ValueKind == JsonValueKind.Null)
        {
            return true;
        }

        JsonDocument? parsedStringDoc = null;
        try
        {
            JsonElement target = element.Value;
            if (target.ValueKind == JsonValueKind.String)
            {
                var rawStr = target.GetString();
                if (string.IsNullOrWhiteSpace(rawStr))
                    return true;

                if (rawStr.Length > MaxTableThemeJsonLength)
                {
                    errorMessage = "표 테마 설정(tableThemeJson) 크기가 허용 한도를 초과했습니다.";
                    return false;
                }

                try
                {
                    parsedStringDoc = JsonDocument.Parse(rawStr);
                    target = parsedStringDoc.RootElement;
                }
                catch
                {
                    errorMessage = "표 테마 설정(tableThemeJson)이 유효한 JSON 객체 형식이 아닙니다.";
                    return false;
                }
            }

            if (target.ValueKind != JsonValueKind.Object)
            {
                errorMessage = "표 테마 설정(tableThemeJson)은 JSON 객체 형식이어야 합니다.";
                return false;
            }

            var rawObjectText = target.GetRawText();
            if (rawObjectText.Length > MaxTableThemeJsonLength)
            {
                errorMessage = "표 테마 설정(tableThemeJson) 크기가 허용 한도를 초과했습니다.";
                return false;
            }

            var normalizedDict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in target.EnumerateObject())
            {
                if (normalizedDict.Count >= MaxTableThemeKeys)
                {
                    errorMessage = $"표 테마 설정(tableThemeJson) 속성은 최대 {MaxTableThemeKeys}개까지 허용됩니다.";
                    return false;
                }

                var key = prop.Name?.Trim() ?? string.Empty;
                if (string.IsNullOrEmpty(key) ||
                    key.Length > 100 ||
                    ContainsControlChars(key) ||
                    ContainsForbiddenCssToken(key))
                {
                    errorMessage = "표 테마 설정(tableThemeJson)에 허용되지 않는 속성 키가 포함되어 있습니다.";
                    return false;
                }

                if (prop.Value.ValueKind == JsonValueKind.Null ||
                    prop.Value.ValueKind == JsonValueKind.Undefined)
                {
                    continue;
                }

                string valStr = prop.Value.ValueKind switch
                {
                    JsonValueKind.String => prop.Value.GetString() ?? string.Empty,
                    JsonValueKind.Number => prop.Value.GetRawText(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    _ => prop.Value.GetRawText()
                };

                if (valStr.Length > 1000 ||
                    ContainsControlChars(valStr) ||
                    ContainsForbiddenCssToken(valStr))
                {
                    errorMessage = "표 테마 설정(tableThemeJson) 값에 허용되지 않는 스크립트 또는 스타일 구문이 포함되어 있습니다.";
                    return false;
                }

                normalizedDict[key] = valStr;
            }

            normalizedJson = normalizedDict.Count == 0
                ? null
                : JsonSerializer.Serialize(normalizedDict);
            return true;
        }
        finally
        {
            parsedStringDoc?.Dispose();
        }
    }

    private static string SanitizeColorOrFallback(string? color, string fallback)
    {
        if (string.IsNullOrWhiteSpace(color))
            return fallback;

        var trimmed = color.Trim();
        return IsValidColorToken(trimmed, MaxPaletteColorLength) ? trimmed : fallback;
    }

    private static string[] ParsePalette(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return Array.Empty<string>();

        try
        {
            var arr = JsonSerializer.Deserialize<string[]>(json);
            if (arr == null || arr.Length == 0)
                return Array.Empty<string>();

            return arr
                .Where(c => IsValidColorToken(c, MaxPaletteColorLength))
                .Take(MaxPaletteItems)
                .ToArray();
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private static Dictionary<string, string>? ParseTableTheme(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;

        try
        {
            var rawDict = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (rawDict == null)
                return null;

            var safeDict = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kvp in rawDict)
            {
                if (string.IsNullOrWhiteSpace(kvp.Key) ||
                    ContainsControlChars(kvp.Key) ||
                    ContainsForbiddenCssToken(kvp.Key))
                {
                    continue;
                }

                var val = kvp.Value ?? string.Empty;
                if (ContainsControlChars(val) || ContainsForbiddenCssToken(val))
                {
                    continue;
                }

                safeDict[kvp.Key] = val;
            }

            return safeDict.Count > 0 ? safeDict : rawDict.Count == 0 ? safeDict : null;
        }
        catch
        {
            return null;
        }
    }

    public class ThemeGetRequest
    {
        public string? User { get; set; }
        public string? Projectnum { get; set; }
    }

    public class ThemeSaveRequest
    {
        public string? User { get; set; }
        public string? Projectnum { get; set; }
        public string? Projectname { get; set; }
        public string? Primary { get; set; }
        public string? Secondary { get; set; }
        public string? Surface { get; set; }
        public bool IsDefault { get; set; }
        public List<string>? ExtractedPalette { get; set; }
        public JsonElement? TableThemeJson { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("table_theme_json")]
        public JsonElement? TableThemeJsonSnake { get; set; }
    }

    public class ThemePresetRequest
    {
        public string? User { get; set; }
    }

    public class ThemePresetAddRequest
    {
        public string? User { get; set; }
        public string? Code { get; set; }
        public string? Name { get; set; }
        public string? Primary { get; set; }
        public string? Secondary { get; set; }
        public string? Surface { get; set; }
        public JsonElement? TableThemeJson { get; set; }

        [System.Text.Json.Serialization.JsonPropertyName("table_theme_json")]
        public JsonElement? TableThemeJsonSnake { get; set; }
    }

    public class ThemePresetDeleteRequest
    {
        public string? User { get; set; }
        public int? PresetId { get; set; }
        public string? Code { get; set; }
    }

    public class ThemeHistoryRequest
    {
        public string? User { get; set; }
        public string? Projectnum { get; set; }
    }
}
