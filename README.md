# 모블공업(주) · 기어 검사 자동화

모블공업(주) 기어 검사 자동화 프로젝트의 Windows 작업자 프로그램, 장비 제어 코드, 중앙 서버, 모바일 관리자 앱을 담고 있습니다. 작업자 프로그램에서는 기어 공급, 외관·높이 검사, 팔레트 적재와 AGV 이송을 한 화면에서 운영합니다. 작업자 프로그램은 **2026년 12월 8일 최종본**을 기준으로 합니다.

## 공정과 소스

| 공정 | 주요 동작 | PC 소스 | 장비 코드 |
| --- | --- | --- | --- |
| CAM1 공급부 | 공급팔, 투입 실린더, 공급 카메라 | [VisionCell.Supply](소스/VisionCell.Supply/), [Teaching.Core](소스/Teaching.Core/) | [라즈베리파이 중계](장비/CAM1/pi/relay.py), [Arduino Uno 펌웨어](장비/CAM1/arduino/TeachingUno/) |
| CAM2 검사부 | 상단 외관·QR·직경, 측면 높이, 검사 사진과 결과 전송, 불량 배출 | [C# 검사 워커](소스/VisionCell.Cam2Inspection/), [작업자 화면](소스/VisionCell.Wpf/) | [Raspberry Pi 5 배출 제어](장비/CAM2/cam2_reject_pi.py) |
| CAM3 적재부 | 적재팔, 컨베이어 시작·정지, 6칸 만재 감지와 빈 팔레트 확인 | [PalletArm](소스/VisionCell.Wpf/PalletArm/) | [라즈베리파이 중계](장비/CAM3/arm_wifi2.py), [컨베이어 Mega 보관본](장비/로컬보관코드_실장비일치미확인/MegaArmConveyor/) |
| AGV 1 | 정상 팔레트 이송, ESP-01 연결과 운행 상태 | [ESP 클라이언트](소스/VisionCell.Wpf/Agv1EspClient.cs) | [Wi-Fi 펌웨어](장비/AGV1/agv1_wifi/) |
| AGV 2 | 불량품 이송, 라인 추종과 지게 제어 | [라즈베리파이 클라이언트](소스/VisionCell.Wpf/Agv2BridgeClient.cs) | [주행·중계 파이썬](장비/AGV2/) |

[작업자 프로그램](소스/VisionCell.Wpf/)은 장비 상태, 경보, 제품 이력과 Excel·PDF 보고서를 표시합니다. [AI 도우미](소스/VisionCell.Wpf/Assistant/)는 공정 기록을 읽어 현황과 일일보고서를 보여 줍니다. 로컬 Ollama에 기본 모델 `qwen3:4b-instruct-2507-q4_K_M`을 설치하면 설명을 생성하며, 모델 연결이 없을 때도 기록 요약을 볼 수 있습니다.

일일보고서는 공급, 검사, 불량률, 적재 확인, 정지·오류를 순서대로 보여 줍니다. 중앙 서버 기록을 우선 조회하고 연결이 끊기면 작업자 PC 기록으로 요약합니다. 조회하지 못한 집계는 **확인 불가**로 표시합니다.

## 자동 운전 흐름

1. **공급과 검사** · CAM1이 기어를 공급합니다. CAM2가 상단 외관·QR 검사와 측면 높이 검사를 합쳐 판정하고, 결과와 검사 사진을 중앙 서버로 전송합니다. 불량 배출은 Raspberry Pi 5가 제어합니다.
2. **적재와 이송** · CAM3는 시작할 때 팔레트 6칸의 가장자리 영상을 기억합니다. 만재를 확인하면 설비 정지와 적재팔 후퇴를 확인한 뒤 AGV 1에 출발을 요청합니다. AGV 1의 첫 주행을 확인한 후 3초 뒤 AGV 2에 출발을 요청합니다.
3. **팔레트 교체** · AGV 1 복귀와 빈 팔레트의 안착을 확인하면 교체를 기록합니다. 메인 연속운전은 재개 조건을 확인한 뒤 이어집니다. CAM3 단독 운전은 교체 확인 후 정지 상태를 유지합니다.

운전 중 정지나 연결 끊김으로 교체 확인이 끝나지 않으면, 현장에서 차량 정차와 팔레트 안착을 확인한 뒤 CAM3의 **팔레트 교체 수동 확인**을 사용합니다.

12월 8일 최종본에서는 비상정지 후 작업구역·팔 위치·집게 확인을 먼저 할 수 있습니다. 운전 재개는 물리 비상정지 버튼을 해제한 뒤 **시작**을 눌러야 하며, 프로그램은 배출 파이 연결과 운전 조건을 다시 확인합니다.

## 모바일 관리자 앱

[GearAdminApp](앱/GearAdminApp/)은 Android와 iPhone에서 중앙 서버의 관리자 페이지(`/admin/`)를 여는 .NET MAUI 앱입니다. **서버 주소** 메뉴에 현장 서버 주소를 입력하고 관리자 계정으로 로그인합니다. 플랫폼별 빌드와 실기기 실행 절차는 [앱 README](앱/GearAdminApp/README.md)에 있습니다.

## 중앙 서버

[V5 중앙 서버](서버/ServerCs_v5/)는 ASP.NET Core와 SQLite를 사용해 작업자 인증, 검사 결과와 사진, 공정 작업 로그, 장비 상태와 AGV 운행 기록을 처리합니다. 같은 서버가 모바일 관리자 웹 화면 `/admin/`도 제공합니다. Windows 서버 관리 프로그램과 DB 변환 스크립트를 포함한 설치 방법은 [서버 README](서버/README.md)에 있습니다.

## 빌드와 현장 실행

Windows x64에서 .NET 8 SDK와 Windows SDK가 필요합니다. CAM2 상세 화면은 Microsoft Edge WebView2 런타임을 사용합니다. 저장소 루트에서 다음 명령을 실행합니다.

```powershell
dotnet build .\소스\VisionCell.Wpf\VisionCell.sln -c Release
dotnet publish .\소스\VisionCell.Wpf\VisionCell.Wpf.csproj -c Release -p:PublishProfile=Compact -o .\Windows-x64_CAM3_ServerEvents
```

현장 실행에는 빌드 결과 외에 해당 설비의 카메라 보정값과 저장된 로봇 자세가 필요합니다. 팀 내부에서 받은 12월 8일 실행 패키지의 `Inspection`, `저장데이터`, `설정_참고`, `teaching-arm-v1.json`, `teaching-arm-v1.json.camera.json`, `Windows-x64_CAM3_ServerEvents/calibration`을 같은 상대 경로에 둡니다. 이 값들은 각 카메라와 로봇 설치 상태에 대응합니다. [Start_VisionCell.cmd](Start_VisionCell.cmd)는 저장 자세를 Windows 사용자 프로필에 적용한 뒤 프로그램을 실행합니다. 배포 설정이 달라져 기존 자세를 교체할 때는 초기화 스크립트가 이전 값을 별도 폴더에 백업합니다.

작업자 로그인은 외장 지문센서와 팀의 V5 중앙 서버를 사용합니다. AGV 1·2 주소는 로그인 전 시스템 연결에서 설정하고, CAM2 불량 배출 파이는 검사 화면의 **배출 설정**에서 지정합니다. 운영 DB와 현장 설정은 서버 배포 환경에서 관리합니다.

CAM1은 Arduino IDE에서 **Arduino Uno** 보드를 선택해 `장비/CAM1/arduino/TeachingUno/TeachingUno.ino`를 빌드합니다. 작업자 프로그램, 라즈베리파이 중계, 공급부 펌웨어는 통신 프로토콜 2를 사용합니다.

AGV 1의 Wi-Fi 펌웨어는 [wifi_secrets.example.h](장비/AGV1/agv1_wifi/wifi_secrets.example.h)를 같은 폴더의 `wifi_secrets.h`로 복사하고 현장 Wi-Fi 값을 채운 뒤 빌드합니다. 컨베이어 Mega 보관본은 현장 보드와 펌웨어 버전 일치 여부가 확인되지 않은 소스입니다.

## 확인 명령

Windows에서 [ConnectionChecks](소스/ConnectionChecks/)로 연결, 운행 기록, 검사 이력, 팔레트 교체 로직을 확인할 수 있습니다. 옵션 없이 실행하면 기본 검사, `--pallet-agvs`와 `--cam2-archive`는 각 기능별 검사입니다.

```powershell
dotnet run --project .\소스\ConnectionChecks\ConnectionChecks.csproj -c Release
dotnet run --project .\소스\ConnectionChecks\ConnectionChecks.csproj -c Release -- --pallet-agvs
dotnet run --project .\소스\ConnectionChecks\ConnectionChecks.csproj -c Release -- --cam2-archive
```

GitHub의 [기본 저장소 검사](.github/workflows/repository-check.yml)는 추적 파일의 공백 오류와 필수 문서를 검사합니다. 현장 장비 운전과 서버 연결은 해당 환경에서 확인합니다.

## 팀 협업

팀 저장소에서 작업 브랜치를 만들고 `main`으로 PR을 제출합니다. [작업 지침](AGENTS.md), [팀 합의](docs/team-agreement.md), [PR 템플릿](.github/pull_request_template.md)을 참고하세요. 빌드 결과, 현장 보정값, 검사 사진·로그 및 Wi-Fi 설정은 각 배포 환경에서 관리합니다.
