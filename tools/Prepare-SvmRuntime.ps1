param([string]$BuildPython = 'python')
$ErrorActionPreference = 'Stop'
& $BuildPython -c 'import sys,struct; assert sys.version_info[:2]==(3,10) and struct.calcsize("P")==8, "BuildPython must be Python 3.10 x64"'
if ($LASTEXITCODE -ne 0) { throw '构建用Python须为3.10 x64。' }
$repo = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$destination = Join-Path $repo 'SvmRuntime\Python'
if (Test-Path -LiteralPath $destination) { throw "运行时目录已存在，请先核验，禁止覆盖：$destination" }
$cache = Join-Path $repo 'build\svm-runtime-download'
New-Item -ItemType Directory -Force -Path $cache | Out-Null
$archive = Join-Path $cache 'python-3.10.11-embed-amd64.zip'
$url = 'https://www.python.org/ftp/python/3.10.11/python-3.10.11-embed-amd64.zip'
if (-not (Test-Path -LiteralPath $archive)) { Invoke-WebRequest -Uri $url -OutFile $archive }
if ((Get-FileHash -LiteralPath $archive).Hash -ne '608619F8619075629C9C69F361352A0DA6ED7E62F83A0E19C63E0EA32EB7629D') {
    throw 'Python 3.10.11官方嵌入包哈希与已验证版本不一致。'
}
[IO.Compression.ZipFile]::ExtractToDirectory($archive, $destination)
foreach ($name in @('python.exe','python310.dll')) {
    $signature = Get-AuthenticodeSignature -LiteralPath (Join-Path $destination $name)
    if ($signature.Status -ne 'Valid' -or $signature.SignerCertificate.Subject -notmatch 'Python Software Foundation') {
        throw "官方Python运行时签名核验失败：$name"
    }
}
# _pth keeps interpreter imports independent of the customer's registry, PYTHONPATH and user packages.
@('python310.zip','.','Lib\site-packages','..','import site') |
    Set-Content -LiteralPath (Join-Path $destination 'python310._pth') -Encoding ascii
$report = Join-Path $cache 'pip-report.json'
& $BuildPython -m pip --isolated install --index-url https://pypi.org/simple --only-binary=:all: --no-binary=npTDMS --no-compile --no-cache-dir --disable-pip-version-check --no-warn-script-location --target (Join-Path $destination 'Lib\site-packages') --report $report -r (Join-Path $repo 'SvmRuntime\requirements-windows-runtime.txt')
if ($LASTEXITCODE -ne 0) { throw 'SVM运行库安装失败，保留构建目录以供排查。' }
$packages = (Get-Content -LiteralPath $report -Raw | ConvertFrom-Json).install | ForEach-Object {
    [ordered]@{name=$_.metadata.name;version=$_.metadata.version;url=$_.download_info.url;sha256=$_.download_info.archive_info.hashes.sha256}
}
[ordered]@{Python='3.10.11';Architecture='win-x64';Source=$url;ArchiveSha256=(Get-FileHash -LiteralPath $archive).Hash;Packages=@($packages)} |
    ConvertTo-Json -Depth 6 | Set-Content -LiteralPath (Join-Path $destination 'runtime-manifest.json') -Encoding utf8
& (Join-Path $destination 'python.exe') -I -X utf8 -B -c 'import sys,struct,numpy,scipy,sklearn,joblib,soundfile,cffi,threadpoolctl,nptdms; assert struct.calcsize("P")==8; assert sys.flags.isolated and sys.flags.no_user_site and sys.flags.ignore_environment; print(sys.executable); print("PASS embedded SVM/TDMS imports; isolated=",sys.flags.isolated)'
if ($LASTEXITCODE -ne 0) { throw '随包SVM运行环境导入检查未通过。' }
