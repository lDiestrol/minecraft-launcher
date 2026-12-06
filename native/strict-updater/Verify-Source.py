import pathlib, subprocess, sys
source=pathlib.Path(sys.argv[1]); patch=pathlib.Path(sys.argv[2])
if subprocess.check_output(['git','rev-parse','HEAD'],cwd=source).decode().strip() != '92d6a1c91716729d449034df5c50307dcce39493':raise SystemExit('Pinned source commit mismatch')
actual = subprocess.check_output(['git','diff','--binary'],cwd=source)
for name in subprocess.check_output(['git','ls-files','--others','--exclude-standard'],cwd=source).decode().splitlines():
    result = subprocess.run(['git','diff','--no-index','--binary','--','/dev/null',name],cwd=source,stdout=subprocess.PIPE)
    if result.returncode not in (0, 1): raise SystemExit('Cannot inspect untracked native source')
    actual += result.stdout
if actual != patch.read_bytes():raise SystemExit('Native source differs from the reviewed patch')
