[CmdletBinding()]
param(
    [uri]$Server = 'http://192.168.0.178:8004/',
    [string]$AgvId = 'AGV2',
    [pscredential]$Admin,
    [switch]$ReissueFingerprintSecret,
    [string]$FingerprintSettingsPath = (Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'VisionCell\fingerprint.json'),
    [string]$Agv1Id = 'AGV1'
)
$ErrorActionPreference = 'Stop'
if ($Server.Scheme -notin @('http','https') -or $Server.UserInfo -or $Server.Query -or $Server.Fragment -or $Server.AbsolutePath -ne '/') {
    throw 'V5 중앙 서버 주소를 확인하세요.'
}
if ([string]::IsNullOrWhiteSpace($AgvId) -or [string]::IsNullOrWhiteSpace($Agv1Id)) { throw '등록할 AGV 장비 ID가 필요합니다.' }
if (!$Admin) { $Admin = Get-Credential -Message 'V5 중앙 서버의 관리자 계정을 입력하세요.' }
if (!$Admin) { throw '관리자 로그인을 취소했습니다.' }
$headers = @{}
function Invoke-V5([string]$Method, [string]$Route, $Payload) {
    $options = @{ Uri = [uri]::new($Server, $Route); Method = $Method; Headers = $headers; TimeoutSec = 8; MaximumRedirection = 0; ErrorAction = 'Stop' }
    if ($null -ne $Payload) {
        $options.ContentType = 'application/json; charset=utf-8'
        $options.Body = [Text.Encoding]::UTF8.GetBytes(($Payload | ConvertTo-Json -Compress))
    }
    Invoke-RestMethod @options
}
$session = Invoke-V5 POST 'auth/login' @{ username = $Admin.UserName; password = $Admin.GetNetworkCredential().Password }
$headers.Authorization = 'Bearer ' + $session.access_token
try {
    if ($session.role -ne 'ADMIN') { throw '최초 장비 등록에는 V5 관리자 계정이 필요합니다.' }
    $health = Invoke-V5 GET 'health' $null
    if ($health.schema_version -ne 5) { throw '서버의 V5 스키마를 확인하세요.' }
    $devices = @(Invoke-V5 GET 'devices' $null) | ForEach-Object { $_ }
    $required = @(
        @{ device_id = 'CAM1-SUPPLY'; device_type = 'SUPPLY_ARM'; name = 'CAM 1 공급 로봇팔' },
        @{ device_id = 'CAM3-ARM'; device_type = 'LOAD_ARM'; name = 'CAM 3 적재 로봇팔' },
        @{ device_id = 'CAM2-INSPECTION'; device_type = 'INSPECTION_CAMERA'; name = 'CAM 2 외관·높이 검사' },
        @{ device_id = $Agv1Id; device_type = 'AGV'; name = 'AGV 1' },
        @{ device_id = $AgvId; device_type = 'AGV'; name = 'AGV 2' },
        @{ device_id = 'FP-1'; device_type = 'FINGERPRINT_SENSOR'; name = '작업자 지문센서' }
    )
    if (@($required.device_id | Select-Object -Unique).Count -ne $required.Count) { throw 'AGV ID가 다른 장비의 ID와 겹칩니다.' }
    $newFingerprint = $false
    foreach ($device in $required) {
        $existing = @($devices | Where-Object { $_.device_id -ceq $device.device_id })
        if ($existing) {
            $legacySensor = $device.device_id -eq 'FP-1' -and $existing[0].device_type -ieq 'FINGERPRINT'
            if (!$legacySensor -and $existing[0].device_type -ine $device.device_type) {
                throw "$($device.device_id) 장비 유형이 다릅니다. 서버 장비 목록을 확인하세요."
            }
            Write-Host "$($device.device_id) · 기존 등록 확인"
            continue
        }
        $null = Invoke-V5 POST 'devices' $device
        if ($device.device_id -eq 'FP-1') { $newFingerprint = $true }
        Write-Host "$($device.device_id) · 등록 완료"
    }
    if ($newFingerprint -or $ReissueFingerprintSecret) {
        $saved = if (Test-Path -LiteralPath $FingerprintSettingsPath) {
            Get-Content -LiteralPath $FingerprintSettingsPath -Raw -Encoding UTF8 | ConvertFrom-Json
        }
        if ($saved -and ($saved.DeviceId -ne 'FP-1' -or [uri]$saved.Server -ne $Server)) {
            throw '현재 Windows 계정의 지문 설정이 다른 센서 또는 서버를 가리킵니다. 지문센서 설정을 확인하세요.'
        }
        if (!$newFingerprint -and !( $PSCmdlet.ShouldContinue('기존 FP-1 비밀값을 교체하면 예전 값은 사용할 수 없습니다.', '지문 장치 비밀값 재발급') )) { return }
        $folder = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($FingerprintSettingsPath))
        $null = [IO.Directory]::CreateDirectory($folder)
        Add-Type -AssemblyName System.Security
        $issued = Invoke-V5 POST 'devices/FP-1/credential' $null
        $encrypted = [Security.Cryptography.ProtectedData]::Protect([Text.Encoding]::UTF8.GetBytes($issued.device_secret), $null, [Security.Cryptography.DataProtectionScope]::CurrentUser)
        $settings = [ordered]@{ Server = $Server.AbsoluteUri.TrimEnd('/'); Port = [string]$saved.Port; DeviceId = 'FP-1'; ProtectedSecret = [Convert]::ToBase64String($encrypted) }
        $temporary = Join-Path $folder ([Guid]::NewGuid().ToString('N') + '.tmp')
        try {
            [IO.File]::WriteAllText($temporary, ($settings | ConvertTo-Json), [Text.UTF8Encoding]::new($false))
            if ([IO.File]::Exists($FingerprintSettingsPath)) { [IO.File]::Replace($temporary, $FingerprintSettingsPath, $null) }
            else { [IO.File]::Move($temporary, $FingerprintSettingsPath) }
        } finally { if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) } }
        Write-Host '이 Windows 계정에 지문 장치 비밀값을 저장했습니다. VisionCell에서 지문 보드의 COM 포트를 선택하세요.'
    }
} finally {
    try { $null = Invoke-V5 POST 'auth/logout' $null } catch { Write-Warning '관리자 세션 종료 응답을 받지 못했습니다.' }
}
