import pathlib,subprocess,hashlib,json
w=pathlib.Path(r'D:\LauncherBuild\R012');s=w/'native-source'
def diff():
 data=subprocess.check_output(['git','diff','--binary'],cwd=s)
 for name in subprocess.check_output(['git','ls-files','--others','--exclude-standard'],cwd=s).decode().splitlines():
  data+=subprocess.run(['git','diff','--no-index','--binary','--','/dev/null',name],cwd=s,stdout=subprocess.PIPE).stdout
 return data
if __name__=='__main__':
 import sys
 patch=diff(); digest=hashlib.sha256(patch).hexdigest().upper()
 if len(sys.argv)>1 and sys.argv[1]=='freeze':
  (w/'artifacts/native-source.patch').write_bytes(patch)
  (w/'artifacts/native-source-fingerprint.json').write_text(json.dumps(dict(Commit=subprocess.check_output(['git','rev-parse','HEAD'],cwd=s).decode().strip(),SHA256=digest),indent=2))
 else:
  old=json.loads((w/'artifacts/native-source-fingerprint.json').read_text());assert old['Commit']=='92d6a1c91716729d449034df5c50307dcce39493';assert digest==old['SHA256'],'Source changed after freeze'
 print(digest)
