param([ValidateSet('update','setup','stub','unit')][string]$Mode='update',[Parameter(Mandatory=$true)][string]$Label)
$ErrorActionPreference='Stop';$PSNativeCommandUseErrorActionPreference=$false
$w='D:\LauncherBuild\R012';$c='C:\LauncherR01\artifacts\r012\tools'
if($Label -notmatch '^[a-zA-Z0-9-]+$' -or (Test-Path "$w\logs\$Label.log")){throw 'New build label required'}
$v=Get-Volume -DriveLetter D
if($v.Path -ne '\\?\Volume{546009dc-4b8a-43af-bafd-955cc9bf2dd6}\' -or $v.SizeRemaining -lt 6GB -or $v.HealthStatus -ne 'Healthy'){throw 'D identity/space/health blocked build'}
& 'C:\Users\Win11-test\.cache\codex-runtimes\codex-primary-runtime\dependencies\python\python.exe' -B "$w\tools\Source-Fingerprint.py"
if($LASTEXITCODE -ne 0){throw 'Frozen source mismatch'}
$rust="$c\rust\bin";$llvm="$c\llvm-mingw-extracted\llvm-mingw-20261020-ucrt-x86_64\bin"
$env:CARGO_HOME="$w\cargo-home";$env:CARGO_TARGET_DIR="$w\cargo-target";$env:TEMP="$w\temp";$env:TMP=$env:TEMP
$env:PATH="$rust;$llvm;"+$env:PATH
$env:CARGO_TARGET_X86_64_PC_WINDOWS_GNU_LINKER="$w\tools\link-host.cmd"
$env:CARGO_TARGET_X86_64_PC_WINDOWS_MSVC_LINKER="$llvm\lld-link.exe"
$env:CC_x86_64_pc_windows_msvc="$w\tools\clang-msvc.cmd";$env:AR_x86_64_pc_windows_msvc="$llvm\llvm-lib.exe"
$env:INCLUDE="$c\msvc\crt\include;$c\msvc\sdk\include\ucrt;$c\msvc\sdk\include\shared;$c\msvc\sdk\include\um;$c\msvc\sdk\include\winrt"
$env:LIB="$c\msvc\crt\lib\x86_64;$c\msvc\sdk\lib\ucrt\x86_64;$c\msvc\sdk\lib\um\x86_64"
$env:RC="$llvm\llvm-rc.exe";$env:R012_RESOURCE_TOOLKIT=$llvm
# C tools and aliases are read-only; all generated inputs, outputs and caches are on D.
if(-not(Test-Path "$llvm\rc.exe") -or -not(Test-Path "$llvm\lld-link.exe")){throw 'Pinned tool alias missing; C must not be modified'}
$env:RUSTFLAGS='-Ctarget-feature=+crt-static -Clink-arg=/Brepro -Clink-arg=/timestamp:0 --remap-path-prefix=D:\LauncherBuild\R012\native-source=/velopack --remap-path-prefix=D:\LauncherBuild\R012\cargo-home=/cargo'
$env:R012_TEST_ROOT="$w\sdk-tests\native-unit-$Label"
if($Mode -eq 'unit'){[IO.Directory]::CreateDirectory($env:R012_TEST_ROOT)|Out-Null;$a=@('test','--release','--locked','--lib','-p','velopack','--features','file-logging,unstable','--target','x86_64-pc-windows-msvc','strict_','--','--nocapture')}
else{$a=@('rustc','--locked','--release','-p','velopack_bins','--features','windows','--bin',$Mode,'--target','x86_64-pc-windows-msvc','-j','2','--','-Clink-arg=/debug:none')}
$start=[DateTime]::UtcNow
& "$rust\cargo.exe" @a *> "$w\logs\$Label.log"
$code=$LASTEXITCODE
@{Mode=$Mode;Label=$Label;Arguments=$a;ExitCode=$code;StartUTC=$start.ToString('o');EndUTC=[DateTime]::UtcNow.ToString('o');Source=(Get-Content "$w\artifacts\native-source-fingerprint.json" -Raw|ConvertFrom-Json);RustFlags=$env:RUSTFLAGS;ToolRootReadOnly=$c;CargoHome=$env:CARGO_HOME;CargoTarget=$env:CARGO_TARGET_DIR;Temp=$env:TEMP;DFreeBefore=$v.SizeRemaining;DFreeAfter=(Get-PSDrive D).Free;CFreeAfter=(Get-PSDrive C).Free}|ConvertTo-Json -Depth 6|Set-Content "$w\artifacts\$Label.json"
Get-Content "$w\logs\$Label.log" -Tail 20
if($code -eq 0 -and $Mode -ne 'unit'){
 $out="$w\native-output\$Label";[IO.Directory]::CreateDirectory($out)|Out-Null
 Copy-Item -LiteralPath "$w\cargo-target\x86_64-pc-windows-msvc\release\$Mode.exe" -Destination "$out\$Mode.exe"
 Get-FileHash -LiteralPath "$out\$Mode.exe"
}
exit $code
