# 지문 로그인 초기 설정 (중앙 서버 V5): 센서 장치 등록, 장치 비밀값 발급, 작업자 계정 만들기.
# 서버를 켠 상태에서 지문_초기설정.cmd 를 실행합니다. 비밀번호는 화면에 보이지 않고 파일에 저장하지 않습니다.
param(
    [string]$Server = 'http://127.0.0.1:8004',
    [string]$DeviceId = 'FP-1',
    [string]$AdminUser,
    [securestring]$AdminPassword,
    [string]$WorkerUser,
    [securestring]$WorkerPassword,
    [switch]$ReplaceSecret,
    [switch]$NoClipboard
)
$ErrorActionPreference = 'Stop'
$interactive = -not $AdminPassword

function Get-Plain([securestring]$value) {
    $pointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($value)
    try { [Runtime.InteropServices.Marshal]::PtrToStringBSTR($pointer) }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($pointer) }
}

function Invoke-Server([string]$Method, [string]$Path, $Body) {
    $request = @{ Method = $Method; Uri = "$Server$Path"; TimeoutSec = 10; Headers = $script:headers }
    if ($null -ne $Body) {
        $request.Body = [Text.Encoding]::UTF8.GetBytes(($Body | ConvertTo-Json -Compress))
        $request.ContentType = 'application/json; charset=utf-8'
    }
    Invoke-RestMethod @request
}

$script:headers = @{}
$Server = $Server.TrimEnd('/')
try {
    $health = Invoke-Server GET '/health' $null
} catch {
    Write-Host "서버에 연결할 수 없습니다: $Server  (서버를 먼저 켜 주세요)" -ForegroundColor Red
    exit 1
}
if ($health.schema_version -ne 5) { Write-Host "V5 서버가 아닙니다 (schema $($health.schema_version))." -ForegroundColor Red; exit 1 }

if (-not $AdminUser) { $AdminUser = Read-Host '관리자 아이디' }
if (-not $AdminPassword) { $AdminPassword = Read-Host '관리자 비밀번호' -AsSecureString }
try {
    $login = Invoke-Server POST '/auth/login' @{ username = $AdminUser; password = (Get-Plain $AdminPassword) }
} catch {
    Write-Host '관리자 로그인에 실패했습니다. 아이디와 비밀번호를 확인하세요.' -ForegroundColor Red
    exit 1
}
if ($login.role -and $login.role -ne 'ADMIN') { Write-Host '관리자(ADMIN) 계정이 필요합니다.' -ForegroundColor Red; exit 1 }
$script:headers = @{ Authorization = "Bearer $($login.access_token)" }

try {
    # 1. 센서 장치
    $devices = @(Invoke-Server GET '/devices' $null | ForEach-Object { $_ })
    $exists = @($devices | Where-Object { $_.device_id -eq $DeviceId }).Count -gt 0
    if ($exists) { Write-Host "센서 장치 $DeviceId : 이미 등록돼 있습니다." }
    else {
        Invoke-Server POST '/devices' @{ device_id = $DeviceId; name = '작업자 지문센서'; device_type = 'FINGERPRINT' } | Out-Null
        Write-Host "센서 장치 $DeviceId : 등록했습니다."
    }

    # 2. 장치 비밀값 (다시 발급하면 예전 값을 쓰는 PC는 새 값을 입력해야 합니다)
    $issue = $true
    if ($exists -and -not $ReplaceSecret) {
        $issue = $false
        if ($interactive) {
            $issue = (Read-Host '장치 비밀값을 새로 발급할까요? 예전 값은 못 쓰게 됩니다. 처음 설정이면 y (y/N)') -eq 'y'
        }
    }
    if ($issue) {
        $credential = Invoke-Server POST "/devices/$DeviceId/credential" $null
        Write-Host ''
        Write-Host '장치 비밀값 (지금 한 번만 보입니다):' -ForegroundColor Yellow
        Write-Host "  $($credential.device_secret)"
        if (-not $NoClipboard) {
            Set-Clipboard -Value $credential.device_secret
            Write-Host '  클립보드에도 복사했습니다. 작업자 PC의 [지문센서 설정]에 붙여 넣으세요.'
        }
    }

    # 3. 작업자 계정
    while ($true) {
        if ($interactive) {
            Write-Host ''
            $WorkerUser = Read-Host '만들 작업자 아이디 (영문·숫자, 그만 만들려면 Enter)'
        }
        if (-not $WorkerUser) { break }
        if ($WorkerUser -notmatch '^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$') {
            Write-Host '아이디는 영문·숫자로 시작하고 영문·숫자·_ . - 만 쓸 수 있습니다.' -ForegroundColor Red
            if ($interactive) { continue } else { break }
        }
        if ($interactive) {
            $WorkerPassword = Read-Host '작업자 비밀번호 (10자 이상)' -AsSecureString
            $again = Read-Host '비밀번호 다시 입력' -AsSecureString
            if ((Get-Plain $again) -cne (Get-Plain $WorkerPassword)) { Write-Host '두 비밀번호가 다릅니다.' -ForegroundColor Red; continue }
        }
        if ((Get-Plain $WorkerPassword).Length -lt 10) {
            Write-Host '비밀번호는 10자 이상이어야 합니다.' -ForegroundColor Red
            if ($interactive) { continue } else { break }
        }
        try {
            Invoke-Server POST '/users' @{ user_id = $WorkerUser; username = $WorkerUser; password = (Get-Plain $WorkerPassword); role = 'OPERATOR' } | Out-Null
            Write-Host "작업자 계정 $WorkerUser : 만들었습니다."
        } catch {
            Write-Host "계정을 만들지 못했습니다 (같은 아이디가 있는지 확인): $($_.Exception.Message)" -ForegroundColor Red
        }
        if (-not $interactive) { break }
    }
    Write-Host ''
    Write-Host '끝났습니다. 작업자 PC에서 아이디로 한 번 로그인하면 지문 등록 창이 열립니다.'
} finally {
    try { Invoke-Server POST '/auth/logout' $null | Out-Null } catch { }
}
