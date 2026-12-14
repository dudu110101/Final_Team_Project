# 모블공업(주) V5 중앙 서버

중앙 서버는 작업자 PC의 인증, CAM2 검사 기록·사진, 공급·적재 작업 로그, 장비 상태, AGV 운행 기록을 SQLite에 저장합니다. 모바일 관리자 앱은 같은 서버의 `/admin/`을 엽니다.

| 경로 | 구성 |
| --- | --- |
| [ServerCs_v5/GearServer.Api](ServerCs_v5/GearServer.Api/) | ASP.NET Core .NET 8 API |
| [ServerCs_v5/Manager](ServerCs_v5/Manager/) | Windows WPF 서버 관리자 |
| [ServerCs_v5/mobile_admin](ServerCs_v5/mobile_admin/) | 서버가 `/admin/`에서 제공하는 웹 화면 |
| [DB](DB/) | 초기 스키마와 버전별 SQLite 변환 스크립트 |

## 빌드 및 실행

저장소 루트에서 .NET 8 SDK로 API를 빌드합니다. 서버 관리자 빌드와 아래 PowerShell 시작 스크립트는 Windows에서 실행합니다.

```powershell
Set-Location .\서버\ServerCs_v5
dotnet build .\GearServer.Api\GearServer.Api.csproj -c Release
dotnet build .\Manager\ServerCsManager.csproj -c Release
Copy-Item .\server_config.example.json .\server_config.json
```

`server_config.json`의 `db_path`를 팀 내부에서 준비한 SQLite v5 DB로 지정합니다. 경로는 설정 파일이 있는 폴더를 기준으로 해석하며, `GEAR_DB_PATH`로도 지정할 수 있습니다. DB 파일이 존재하고 스키마가 v5여야 시작합니다. 최초 관리자 등록은 Windows 서버 관리 프로그램에서 진행합니다.

```powershell
.\start_server_cs.ps1
.\open_manager.cmd
```

기본 예제 주소는 `http://127.0.0.1:8004`입니다. `/health`에서 `status`, `database`, `schema_version`을 확인할 수 있고, `/admin/`에서 모바일 관리자 웹 화면을 열 수 있습니다. 다른 PC나 휴대폰에서는 현장 서버 바인딩 주소와 알림용 주소를 설정한 뒤 같은 서버의 **8004 포트**를 사용합니다. 모바일 앱에서도 **서버 주소** 메뉴에 실제 주소와 포트를 입력합니다.

## DB 변환

- [v3 → v4](DB/v4_copy/migrate_v3_to_v4.py)와 [v4 연결 복구 열 추가](DB/v4_copy/add_recovery_to_v4.py)는 v4 복사본 준비에 사용합니다.
- [v4 → v5](DB/v5_copy/migrate_v4_to_v5.py)는 v4 파일을 읽어서 새 v5 파일을 만듭니다. 인수는 `원본 v4 DB`, `새 v5 DB` 순서입니다. `--seed` 옵션은 검증용 장비와 팔레트만 등록합니다.
- [schema_v1.sql](DB/schema_v1.sql)은 초기 v1 스키마입니다. V5 서버는 실행할 때 CAM2와 AGV 기록 테이블을 확인합니다.

운영 DB, 검사 사진, 계정 및 지문 설정, 서버 로그와 백업은 배포 환경에 보관합니다.

## 검증

[서버 테스트](ServerCs_v5/tests/)는 공급·적재 작업 로그와 작업자 PC의 CAM3 전송 형식을 검사합니다. 테스트가 이벤트를 저장하므로 검증용 장비를 등록한 별도 DB에서 실행합니다.
