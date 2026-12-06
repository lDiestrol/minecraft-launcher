import subprocess,sys
from pathlib import Path
c=Path(r'C:\LauncherR01\artifacts\r012\tools')
lib=c/'rust/lib/rustlib/x86_64-pc-windows-gnu/lib/self-contained'
clang=c/'llvm-mingw-extracted/llvm-mingw-20261020-ucrt-x86_64/bin/x86_64-w64-mingw32-clang.exe'
args=sys.argv[1:];startup='dllcrt2.o' if '-shared' in args else 'crt2.o'
cmd=[str(clang),'-nostartfiles','-L'+str(lib),str(lib/startup)]
if (lib/'crtbegin.o').exists():cmd.append(str(lib/'crtbegin.o'))
cmd.extend(args)
if (lib/'crtend.o').exists():cmd.append(str(lib/'crtend.o'))
sys.exit(subprocess.run(cmd).returncode)
