# 설문온 브랜드 테마 API (`surveyon-theme-api`)

본 프로젝트는 **설문온(Surveyon) 및 H-SRT 고객사 브랜드 테마 설정 백엔드 서비스(`/APIs/t/theme/*`)**입니다.
ASP.NET Core 8.0 Web API 및 PostgreSQL(`HTheme`, `HOpen`) 기반으로 동작하며, 모든 요청의 인증은 중앙 로그인 서버(`P`: `/APIs/p/login/token/validate`)와 S2S 연동으로 검증합니다.

---

## 프로젝트 디렉터리 구조

```
surveyon-theme-api/
├── README.md                              # 프로젝트 아키텍처 및 운영/배포 보안 가이드
└── CoreApi/                               # [.NET 8 Web API 백엔드]
    ├── Program.cs                         # DI, DbContext, CORS, 보안 헤더, HttpClient("AuthCore") 설정
    ├── CoreApi.csproj                     # Self-contained(win-x64) 및 클린 배포 설정 (pdb/appsettings 제외)
    ├── web.config                         # IIS In-Process 호스팅, 민감 파일 404 차단 및 X-Powered-By 제거
    ├── appsettings.example.json           # 환경설정 템플릿 (실제 appsettings*.json은 Git 미추적)
    ├── Common/
    │   └── ApiResponse.cs                 # HRC 표준 HTTP 200 JSON 응답 래퍼 (success: "777" / errorcode)
    ├── Controllers/
    │   └── ThemeController.cs             # 브랜드 테마 조회/저장/이력 및 프리셋 관리 API (/APIs/t/theme/*)
    ├── Services/
    │   ├── ErrorCodeService.cs            # PostgresHO(HOpen) pro_error_code 에러 메시지 매핑 서비스
    │   └── ProjectPermissionService.cs    # PostgresHO(HOpen) 기반 프로젝트 접근 권한 검증 서비스
    ├── Infrastructure/
    │   ├── AuthCheckFilter.cs             # 중앙 P 서버 S2S 토큰 검증, IP 바인딩 캐시, 고객 계정 접근 제어
    │   ├── AuthOption.cs                  # 인증 및 보안 스위치 옵션 모델
    │   └── GlobalExceptionMiddleware.cs   # 전역 예외 캐치 및 표준 JSON 에러 반환 미들웨어
    └── Data/
        ├── AppDbContext.cs                # HTheme DB (theme_brand, theme_preset, theme_history)
        └── PostgresHoDbContext.cs         # HOpen DB (pro_error_code 및 프로젝트 권한 조회)
```

---

## 주요 엔드포인트 (`/APIs/t/theme`)

| 메서드 & 경로 | 설명 | 비고 |
| :--- | :--- | :--- |
| `POST /APIs/t/theme/get` | 프로젝트별 브랜드 테마 단건 조회 | `[AllowCustomerGroup]` (고객 뷰 허용) |
| `POST /APIs/t/theme/save` | 프로젝트별 브랜드 테마 저장 / 기본값 초기화 및 이력 기록 | 사내/허가 계정 전용 |
| `POST /APIs/t/theme/history` | 프로젝트별 브랜드 테마 변경 이력 조회 (최근 20건) | 사내/허가 계정 전용 |
| `POST /APIs/t/theme/presets` | 시스템 기본 프리셋 + 본인 생성 프리셋 목록 조회 | 마스터(`12345678`)는 전체 조회 |
| `POST /APIs/t/theme/presets/add` | 커스텀 브랜드 프리셋 추가 및 본인 프리셋 수정 | 시스템 프리셋/타인 프리셋 수정 차단 |
| `POST /APIs/t/theme/presets/delete` | 본인 생성 커스텀 프리셋 소프트 삭제(`use_yn = 'N'`) | 시스템 프리셋/타인 프리셋 삭제 차단 |

---

## 실행 및 클린 배포 방법

### 1. 로컬 개발 환경 설정 및 실행
1. `CoreApi/appsettings.example.json`을 복사하여 로컬 전용 `CoreApi/appsettings.json`을 구성합니다. (`appsettings*.json`은 절대 Git에 커밋하지 않습니다.)
2. 개발 서버 실행:
```powershell
cd CoreApi
dotnet restore
dotnet run --environment Development
```

### 2. 운영/테스트 IIS 클린 빌드 (`appsettings*.json`, `*.pdb` 0건 보장)
```powershell
dotnet publish CoreApi/CoreApi.csproj -c Release -o ./publish
```
- 배포 전 운영 서버의 기존 파일은 반드시 **웹루트 외부(`D:\DeployBackup\`)**에 백업한 뒤 바이너리만 반영합니다.
