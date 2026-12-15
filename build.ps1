param([switch]$GpuTests)

$ErrorActionPreference = 'Stop'
$vswhere = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe"
$msbuild = & $vswhere -latest -products '*' -find 'MSBuild\Current\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'Install Visual Studio MSBuild and the .NET Framework 4.8 targeting pack.' }
$cmake = (Get-Command cmake.exe -ErrorAction SilentlyContinue).Source
if (-not $cmake) {
    $cmake = & $vswhere -latest -products '*' -find 'Common7\IDE\CommonExtensions\Microsoft\CMake\CMake\bin\cmake.exe' |
        Select-Object -First 1
}
if (-not $cmake) { throw 'Install the Visual Studio C++ desktop workload with CMake and a Windows SDK.' }
$ctest = Join-Path (Split-Path $cmake) 'ctest.exe'
$build = Join-Path $PSScriptRoot 'build'
& $cmake -S $PSScriptRoot -B $build -G 'Visual Studio 17 2022' -A x64
if ($LASTEXITCODE) { throw 'Configure failed' }
& $cmake --build $build --config Release --parallel
if ($LASTEXITCODE) { throw 'Build failed' }
& $msbuild "$PSScriptRoot\gui\Desktop.csproj" /nologo /verbosity:minimal /p:Configuration=Release
if ($LASTEXITCODE) { throw 'Desktop build failed' }
& $ctest --test-dir $build -C Release --output-on-failure
if ($LASTEXITCODE) { throw 'Tests failed' }
& $msbuild "$PSScriptRoot\tests\GuiChecks.csproj" /nologo /verbosity:minimal /p:Configuration=Release
if ($LASTEXITCODE) { throw 'GUI test build failed' }
if ($GpuTests) {
    & "$build\Release\GuiChecks.exe"
    if ($LASTEXITCODE) { throw 'GUI checks failed' }
    & "$build\Release\vram-tester.exe" --self-test
    if ($LASTEXITCODE) { throw 'GPU self-test failed' }
    & "$build\Release\vram-tester.exe" --run --mib 129 --quick --passes 2 --hold-ms 1
    if ($LASTEXITCODE) { throw 'Multi-buffer GPU test failed' }
} else {
    & "$build\Release\GuiChecks.exe" --formula
    if ($LASTEXITCODE) { throw 'Token formula checks failed' }
}
$files = @("$build\Release\VRAM Tester.exe", "$build\Release\vram-engine.dll", "$build\Release\vram-tester.exe", "$PSScriptRoot\README.md", "$PSScriptRoot\docs")
Compress-Archive -LiteralPath $files -DestinationPath "$build\vram-tester-win-x64.zip" -Force
Write-Host "Built $build\Release\VRAM Tester.exe"
Write-Host "Built $build\Release\vram-tester.exe"
Write-Host "Packaged $build\vram-tester-win-x64.zip"
