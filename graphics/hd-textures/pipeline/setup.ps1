# OMDU-HD setup: downloads a private Python + AI tools into one folder.
# Called by OMDU-HD-Pilot.bat. Nothing is installed system-wide.
# Official sources only, pinned versions, hashes checked where the source publishes them.
#
#   powershell -NoProfile -ExecutionPolicy Bypass -File setup.ps1 -Root D:\OMDU-HD -ToolsDir <dir of omdu_tex.py> -PipelineDir <dir of this file>

param(
    [Parameter(Mandatory = $true)][string]$Root,
    [Parameter(Mandatory = $true)][string]$ToolsDir,
    [Parameter(Mandatory = $true)][string]$PipelineDir,
    [int]$MinFreeGB = 40
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

# ------------------------------------------------------------------ pinned versions
$SETUP_VERSION = 'omdu-hd-setup-1'

# python.org publishes MD5 (no SHA256) for this file on its release page.
# 3.12.10 is the last 3.12 release with Windows binaries (3.12.11+ are source-only).
$PY_URL = 'https://www.python.org/ftp/python/3.12.10/python-3.12.10-embed-amd64.zip'
$PY_MD5 = 'FE8EF205F2E9C3BA44D0CF9954E1ABD3'

# pip as a wheel from PyPI (SHA256 from PyPI). Runs itself: python pip.whl/pip install pip.whl
$PIP_URL = 'https://files.pythonhosted.org/packages/81/58/267b69da183283de67d6f1567dca30b7725f556a5a96451a096e426097e4/pip-26.3.1-py3-none-any.whl'
$PIP_SHA = '5A08F47025D7D2502CA1434017098BA9AD26AB253CBFDE8065AA4ACCC0D22AFB'
$GETPIP_URL = 'https://bootstrap.pypa.io/get-pip.py'   # fallback only

# PyTorch CUDA 12.6 build. pip checks the sha256 that download.pytorch.org lists for each wheel.
$TORCH_INDEX = 'https://download.pytorch.org/whl/cu126'
$TORCH_PKGS = @('torch==2.14.1', 'torchvision==0.29.1')
# Everything else from PyPI, pinned.
$PYPI_PKGS = @('spandrel==0.4.2', 'pillow==13.0.0', 'numpy==2.5.5', 'safetensors==0.8.0',
               'einops==0.8.2', 'typing_extensions==4.16.0', 'python-lzo==1.16')

# texconv from microsoft/DirectXTex release "may2026". SHA256 computed from the release asset.
$TEXCONV_URL = 'https://github.com/microsoft/DirectXTex/releases/download/may2026/texconv.exe'
$TEXCONV_SHA = 'DCFDEC10244E02CF5037FBA089C55FB7E1326B1C8181742D77D15FA5CB5EEF06'

# Models: SHA256 and size from the OpenModelDB database (data/models/*.json).
$MODELS = @(
    @{ File = '4x-GameAI-2-0.pth'; Size = 66961958; Required = $true
       Sha = '3E21C3CEBB50E647644E9D1DD6BAB4D49CBDAA4D4B14C4EAAFA1670D8A9F15EF'
       Page = 'https://openmodeldb.info/models/4x-GameAI-2-0'
       Urls = @('https://drive.usercontent.google.com/download?id=15KhApV05F8nEqTa5ZjLE821rhe1k8VOg&export=download&confirm=t',
                'https://drive.google.com/uc?export=download&confirm=1&id=15KhApV05F8nEqTa5ZjLE821rhe1k8VOg',
                'https://drive.usercontent.google.com/download?id=1-s7iSK9ivJaoyvTXwDZvMjuyGG72bTQA&export=download&confirm=t') },
    @{ File = '1x-SpongeBC1-Lite.pth'; Size = 20098601; Required = $false
       Sha = '6D31CDD85E382035BA2946017FD10E9268C70B33BE2EC7FBC0F6D212C509167B'
       Page = 'https://openmodeldb.info/models/1x-SpongeBC1-Lite'
       Urls = @('https://objectstorage.us-phoenix-1.oraclecloud.com/n/ax6ygfvpvzka/b/open-modeldb-files/o/1x-SpongeBC1-Lite.pth') }
)
$VCREDIST_URL = 'https://aka.ms/vs/17/release/vc_redist.x64.exe'

# ------------------------------------------------------------------ helpers
function Say($msg, $color = 'Gray') { Write-Host $msg -ForegroundColor $color }
function Fail($msg) { Write-Host ''; Write-Host "HATA: $msg" -ForegroundColor Red; exit 1 }

function Get-File($url, $dest) {
    $tmp = "$dest.part"
    if (Test-Path $tmp) { Remove-Item $tmp -Force }
    $curl = Join-Path $env:SystemRoot 'System32\curl.exe'
    if (Test-Path $curl) {
        & $curl -L --fail --silent --show-error --retry 3 --retry-delay 3 -o $tmp $url
        if ($LASTEXITCODE -ne 0) { if (Test-Path $tmp) { Remove-Item $tmp -Force }; return $false }
    } else {
        try { Invoke-WebRequest -Uri $url -OutFile $tmp -UseBasicParsing }
        catch { if (Test-Path $tmp) { Remove-Item $tmp -Force }; return $false }
    }
    Move-Item $tmp $dest -Force
    return $true
}

function Test-Hash($path, $hash, $algo = 'SHA256') {
    if (-not (Test-Path $path)) { return $false }
    return ((Get-FileHash -Path $path -Algorithm $algo).Hash -eq $hash.ToUpper())
}

function Get-Verified($name, $urls, $dest, $hash, $algo = 'SHA256') {
    if (Test-Hash $dest $hash $algo) { Say "  $name hazir."; return $true }
    foreach ($u in $urls) {
        Say "  $name indiriliyor..."
        if ((Get-File $u $dest) -and (Test-Hash $dest $hash $algo)) { Say "  $name tamam (dogrulandi)." 'Green'; return $true }
        if (Test-Path $dest) { Remove-Item $dest -Force }
        Say "  Bu adresten olmadi, siradaki deneniyor..." 'Yellow'
    }
    return $false
}

$Py = Join-Path $Root 'python\python.exe'
function Invoke-Py([string[]]$pyArgs) {
    & $Py @pyArgs | Out-Host     # show output; only the exit code is returned
    return $LASTEXITCODE
}

# ------------------------------------------------------------------ start
foreach ($d in @($Root, "$Root\downloads", "$Root\models", "$Root\bin")) {
    if (-not (Test-Path $d)) { New-Item -ItemType Directory -Path $d | Out-Null }
}
$marker = Join-Path $Root 'python\.omdu_setup_ok'
$installed = (Test-Path $marker) -and ((Get-Content $marker -Raw).Trim() -eq $SETUP_VERSION)

# Free space check (first install needs ~10 GB for tools; the rest is room for textures and backups)
$drive = New-Object System.IO.DriveInfo ([System.IO.Path]::GetPathRoot((Resolve-Path $Root).Path))
$freeGB = [math]::Floor($drive.AvailableFreeSpace / 1GB)
$need = if ($installed) { 10 } else { $MinFreeGB }
if ($freeGB -lt $need) {
    Fail "$($drive.Name) surucusunde $freeGB GB bos yer var, en az $need GB gerekli. Yer acip tekrar deneyin."
}

if (-not $installed) {
    Say ''
    Say '=== OMDU-HD kurulum (ilk sefer, internet hizina gore 10-30 dakika) ===' 'Cyan'
    Say "Klasor: $Root   Bos yer: $freeGB GB"

    # 1) Python (embeddable, private to this folder)
    Say '[1/5] Python 3.12.10'
    $pyZip = "$Root\downloads\python-3.12.10-embed-amd64.zip"
    if (-not (Get-Verified 'Python' @($PY_URL) $pyZip $PY_MD5 'MD5')) { Fail 'Python indirilemedi.' }
    if (Test-Path "$Root\python") { Remove-Item "$Root\python" -Recurse -Force }
    Expand-Archive -Path $pyZip -DestinationPath "$Root\python" -Force
    # enable site-packages (embeddable Python ships with "#import site")
    $pth = Get-ChildItem "$Root\python" -Filter 'python3*._pth' | Select-Object -First 1
    $lines = Get-Content $pth.FullName | ForEach-Object { if ($_ -match '^\s*#\s*import site') { 'import site' } else { $_ } }
    if ($lines -notcontains 'import site') { $lines += 'import site' }
    Set-Content -Path $pth.FullName -Value $lines -Encoding ASCII
    New-Item -ItemType Directory -Path "$Root\python\Lib\site-packages" -Force | Out-Null

    # 2) pip
    Say '[2/5] pip'
    $pipWhl = "$Root\downloads\pip-26.3.1-py3-none-any.whl"
    if (Get-Verified 'pip' @($PIP_URL) $pipWhl $PIP_SHA) {
        $rc = Invoke-Py @("$pipWhl\pip", 'install', '--no-index', '--no-warn-script-location', $pipWhl)
    } else { $rc = 1 }
    if ($rc -ne 0) {
        Say '  pip tekerleginden kurulamadi, get-pip.py deneniyor...' 'Yellow'
        if (-not (Get-File $GETPIP_URL "$Root\downloads\get-pip.py")) { Fail 'pip indirilemedi.' }
        if ((Invoke-Py @("$Root\downloads\get-pip.py", 'pip==26.3.1', '--no-warn-script-location')) -ne 0) { Fail 'pip kurulamadi.' }
    }

    # 3) PyTorch (CUDA) + other packages
    Say '[3/5] PyTorch CUDA 12.6 (yaklasik 3 GB indirme, sabir...)'
    $pipArgs = @('-m', 'pip', 'install', '--only-binary=:all:', '--no-warn-script-location', '--disable-pip-version-check')
    if ((Invoke-Py ($pipArgs + $TORCH_PKGS + @('--index-url', $TORCH_INDEX))) -ne 0) { Fail 'PyTorch kurulamadi (internet baglantisini kontrol edin).' }
    Say '  Diger paketler'
    if ((Invoke-Py ($pipArgs + $PYPI_PKGS)) -ne 0) { Fail 'Python paketleri kurulamadi.' }
}

# Extra requirements of omdu_tex.py, if its folder has a requirements.txt (pinned there)
$req = Join-Path $ToolsDir 'requirements.txt'
if ((Test-Path $req) -and -not $installed) {
    if ((Invoke-Py @('-m', 'pip', 'install', '--no-warn-script-location', '--disable-pip-version-check', '-r', $req)) -ne 0) {
        Fail 'omdu_tex.py paketleri kurulamadi.'
    }
}

# Let Python find omdu_tex.py and the pipeline scripts (rewritten every run, folders may move)
$sitePth = "$Root\python\Lib\site-packages\omdu_hd_paths.pth"
Set-Content -Path $sitePth -Value @((Resolve-Path $ToolsDir).Path, (Resolve-Path $PipelineDir).Path) -Encoding ASCII

# 4) texconv
Say '[4/5] texconv (Microsoft DirectXTex)'
if (-not (Get-Verified 'texconv' @($TEXCONV_URL) "$Root\bin\texconv.exe" $TEXCONV_SHA)) { Fail 'texconv indirilemedi.' }

# 5) models
Say '[5/5] AI modelleri (OpenModelDB)'
foreach ($m in $MODELS) {
    $dest = Join-Path "$Root\models" $m.File
    if (-not (Get-Verified $m.File $m.Urls $dest $m.Sha)) {
        if ($m.Required) {
            Say ''
            Say "Model otomatik indirilemedi. Elle indirmek icin:" 'Yellow'
            Say "  1) Su sayfayi acin: $($m.Page)"
            Say "  2) Download dugmesine basin, dosyayi su klasore koyun: $Root\models\"
            Say "     Dosya adi tam olarak: $($m.File)"
            Say "  3) Bu programi tekrar calistirin."
            Start-Process $m.Page
            Fail 'Model eksik.'
        } else {
            Say "  (istege bagli model indirilemedi, atlaniyor: $($m.File))" 'Yellow'
        }
    }
}

# GPU / torch check (first install only; takes a few seconds)
if (-not $installed) {
    Say 'GPU kontrol ediliyor...'
    # no double quotes inside: Windows PowerShell 5.1 does not escape them for native programs
    $check = 'import torch,sys; ok=torch.cuda.is_available(); print(''CUDA:'', ok, torch.cuda.get_device_name(0) if ok else ''-''); sys.exit(0 if ok else 5)'
    $rc = Invoke-Py @('-c', $check)
    if ($rc -ne 0 -and $rc -ne 5) {
        # usually a missing Microsoft Visual C++ runtime -> install the official one
        Say 'PyTorch yuklenemedi; Microsoft Visual C++ calisma zamani kuruluyor (Windows izin isteyebilir)...' 'Yellow'
        $vc = "$Root\downloads\vc_redist.x64.exe"
        if (Get-File $VCREDIST_URL $vc) {
            $sig = Get-AuthenticodeSignature $vc
            if ($sig.Status -ne 'Valid' -or $sig.SignerCertificate.Subject -notmatch 'Microsoft Corporation') { Fail 'vc_redist imzasi dogrulanamadi.' }
            Start-Process -FilePath $vc -ArgumentList '/install', '/passive', '/norestart' -Wait
        }
        $rc = Invoke-Py @('-c', $check)
    }
    if ($rc -eq 5) { Fail 'NVIDIA GPU (CUDA) bulunamadi. NVIDIA App ile ekran karti surucusunu guncelleyin, sonra tekrar deneyin.' }
    if ($rc -ne 0) { Fail 'PyTorch calismadi. Ayrinti yukarida.' }
    Set-Content -Path $marker -Value $SETUP_VERSION -Encoding ASCII
    Say 'Kurulum tamam.' 'Green'
}
exit 0
