# 모블공업(주) 라인 관리자 앱

안드로이드와 아이폰에서 중앙 서버의 관리자 화면을 여는 .NET MAUI 앱이다. 휴대폰을 현장 서버와 같은 Wi-Fi에 연결한 뒤 앱 메뉴의 **서버 주소**에 실제 서버 주소와 포트를 입력한다. 앱이 `/admin/` 경로를 붙여 관리자 화면을 연다.

## 빌드

이 폴더에서 빌드한다. [global.json](global.json)에 지정된 .NET SDK 11.0.100과 MAUI 워크로드가 필요하다. 아이폰 빌드는 Xcode 27.2가 설치된 Mac에서 진행한다. 안드로이드는 JDK와 Android SDK가 필요하다.

```sh
# Mac
dotnet workload install maui-ios maui-android --version 11.0.100.1
dotnet build -f net11.0-ios -p:TargetFrameworks=net11.0-ios -p:RuntimeIdentifier=iossimulator-arm64
dotnet build -f net11.0-android -p:TargetFrameworks=net11.0-android
```

Windows에서는 `maui-android` 워크로드만 설치하고 안드로이드 대상을 빌드할 수 있다. 실제 아이폰에서 실행하려면 Apple 개발 서명과 아이폰 등록이 필요하다. 처음 열 때 아이폰에서 로컬 네트워크 접근을 허용한다.

Android SDK 또는 JDK를 기본 경로 외에 설치했다면 빌드 명령에 `-p:AndroidSdkDirectory="<Android SDK 경로>" -p:JavaSdkDirectory="<JDK 경로>"`를 추가한다.

안드로이드 실기기에서 실행하려면 USB 디버깅을 켜고 `dotnet build -t:Run -f net11.0-android -p:TargetFrameworks=net11.0-android`를 실행한다.

## 현장 확인

1. 휴대폰을 서버 PC와 같은 Wi-Fi에 연결한다.
2. 앱에서 중앙 서버 관리자 계정으로 로그인한다.
3. 서버 주소 변경, 새로고침, 연결 실패 후 다시 시도를 확인한다.

화면과 기능은 서버의 `/admin/`에서 제공하므로 변경된 화면은 앱 새로고침으로 볼 수 있다. 서버가 HTTP인 동안 로그인과 조회는 신뢰하는 현장 Wi-Fi에서 진행한다.
