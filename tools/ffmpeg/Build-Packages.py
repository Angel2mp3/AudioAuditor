"""Build optional LGPL tools from pinned official sources and generate the embedded catalog."""
from pathlib import Path
import argparse, hashlib, json, os, shutil, subprocess, urllib.request, zipfile

ROOT = Path(__file__).resolve().parents[2]
WORK = ROOT / '_local/ffmpeg-build'
FINGERPRINT = 'FCF986EA15E6E293A5644F10B4322F04D67658D8'
SOURCES = [
 ('https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz', '8c3850283eb25fa026482078a04051e0be17347b09ef81a0849bec15a96e002e'),
 ('https://downloads.xiph.org/releases/ogg/libogg-1.3.6.tar.gz', '83e6704730683d004d20e21b8f7f55dcb3383cdf84c0daedf30bde175f774638'),
 ('https://downloads.xiph.org/releases/vorbis/libvorbis-1.3.7.tar.xz', 'b33cc4934322bcbf6efcbacf49e3ca01aadbea4114ec9589d1b1e9d20f72954b'),
 ('https://downloads.xiph.org/releases/opus/opus-1.6.1.tar.gz', '6ffcb593207be92584df15b32466ed64bbec99109f007c82205f0194572411a1'),
 ('https://downloads.sourceforge.net/project/lame/lame/3.100/lame-3.100.tar.gz', 'ddfe36cab873794038ae2c1210557ad34857a4b6bdc515785d1da9e175b1da1e'),
 ('https://ffmpeg.org/releases/ffmpeg-9.0.2.tar.xz.asc', 'd617fd94ea354dadd2a8bb16243d37c44e1e9729b06b6ad58fe30bfb0fa943f2'),
 ('https://ffmpeg.org/ffmpeg-devel.asc', '397b3becedcd5a98769967ff1ff8501ddc89f8368b8f766e4701377d7dbaabe5')]

def digest(path):
 with path.open('rb') as source: return hashlib.file_digest(source, 'sha256').hexdigest()

def verify_sources():
 source = WORK / 'sources'; source.mkdir(parents=True, exist_ok=True)
 records = []
 for url, expected in SOURCES:
  target = source / url.rsplit('/', 1)[1]
  provided = ROOT/'sources'/target.name
  if not target.exists() and provided.is_file(): shutil.copy2(provided, target)
  if not target.exists():
   partial = target.with_suffix(target.suffix + '.partial')
   try:
    with urllib.request.urlopen(url, timeout=90) as incoming, partial.open('xb') as output: shutil.copyfileobj(incoming, output)
    if digest(partial) != expected: raise ValueError('Official source SHA-256 mismatch: ' + target.name)
    partial.rename(target)
   finally: partial.unlink(missing_ok=True)
  if digest(target) != expected: raise ValueError('Cached source SHA-256 mismatch: ' + target.name)
  records.append(dict(url=url, file=target.name, sha256=expected))
 (source/'source-manifest.json').write_text(json.dumps(records, indent=2), encoding='utf-8')
 gpg = shutil.which('gpg')
 if gpg is None and os.name == 'nt':
  candidate = Path(os.environ.get('ProgramFiles', 'C:/Program Files'))/'Git/usr/bin/gpg.exe'
  if candidate.exists(): gpg = str(candidate)
 if gpg is None: raise RuntimeError('GnuPG is required to authenticate official FFmpeg release source.')
 home = WORK/'gnupg'; home.mkdir(exist_ok=True)
 def gpg_path(path):
  value = path.resolve().as_posix()
  return '/' + value[0].lower() + value[2:] if os.name == 'nt' and '/Git/' in Path(gpg).as_posix() else value
 command = [gpg, '--homedir', gpg_path(home), '--batch']
 subprocess.run(command + ['--import', gpg_path(source/'ffmpeg-devel.asc')], check=True, capture_output=True)
 verification = subprocess.run(command + ['--status-fd','1','--verify',gpg_path(source/'ffmpeg-9.0.2.tar.xz.asc'),gpg_path(source/'ffmpeg-9.0.2.tar.xz')], check=True, capture_output=True, text=True)
 if '[GNUPG:] VALIDSIG ' + FINGERPRINT + ' ' not in verification.stdout: raise ValueError('Unexpected FFmpeg signing key.')
 (WORK/'source-signature-verification.txt').write_text(verification.stdout, encoding='utf-8')

def build():
 for name in ['Dockerfile','build.sh']: shutil.copy2(Path(__file__).parent/name, WORK/name)
 subprocess.run(['docker','build','-t','audioauditor-ffmpeg-build:2.5',str(WORK)],check=True)
 for name in ['out','work']: (WORK/name).mkdir(exist_ok=True)
 for rid in ['win-x64','linux-x64','linux-arm64']:
  command=['docker','run','--rm']
  for source,target,readonly in [(WORK/'sources','/sources',True),(WORK/'build.sh','/build-script.sh',True),(WORK/'out','/out',False),(WORK/'work','/build',False)]:
   command += ['--mount',f'type=bind,source={source},target={target}'+(',readonly' if readonly else '')]
  command += ['audioauditor-ffmpeg-build:2.5','bash','/build-script.sh',rid]
  with (WORK/'out'/f'build-{rid}.log').open('w',encoding='utf-8') as log: subprocess.run(command,stdout=log,stderr=subprocess.STDOUT,check=True)

def package():
 output=ROOT/'final-releases/3.0.0/Extended-Formats';output.mkdir(parents=True,exist_ok=True)
 packages=[]
 for rid in ['win-x64','linux-x64','linux-arm64']:
  folder=WORK/'out'/rid;suffix='.exe' if rid.startswith('win-') else ''
  for name in ['ffmpeg'+suffix,'ffprobe'+suffix,'NOTICE.txt','licenses/FFmpeg-LGPL-2.1.txt']:
   if not (folder/name).is_file():raise FileNotFoundError(folder/name)
  configuration=(folder/'build-configuration.txt').read_text()
  if '--disable-gpl' not in configuration or '--disable-nonfree' not in configuration or '--enable-gpl' in configuration or '--enable-nonfree' in configuration:raise ValueError('Unexpected licensing configuration: '+rid)
  contents={p.relative_to(folder).as_posix():p for p in folder.rglob('*') if p.is_file()}
  contents.update({'sources/'+p.name:p for p in (WORK/'sources').iterdir() if p.is_file() and not p.name.endswith('.partial')})
  for name in ['Build-Packages.py','Dockerfile','build.sh','README.md']:contents['sources/build/'+name]=Path(__file__).parent/name
  license = ROOT/'LICENSE' if (ROOT/'LICENSE').is_file() else Path(__file__).parent/'LICENSE'
  contents['sources/build/LICENSE'] = license
  contents['sources/signature-verification.txt']=WORK/'source-signature-verification.txt'
  filename='AudioAuditor-FFmpeg-9.0.2-'+rid+'.zip';target=output/filename
  if target.exists():raise FileExistsError('Preserve the previous package before rebuilding: '+str(target))
  with zipfile.ZipFile(target,'x',zipfile.ZIP_DEFLATED,compresslevel=6) as archive:
   for name,path in sorted(contents.items()):
    info=zipfile.ZipInfo(name,date_time=(2026,9,18,0,0,0));info.compress_type=zipfile.ZIP_DEFLATED
    info.external_attr=(0o100755 if name in ('ffmpeg','ffprobe') else 0o100644)<<16
    archive.writestr(info,path.read_bytes())
  checksum=digest(target)
  target.with_suffix('.zip.sha256').write_text(checksum+'  '+filename+'\n',encoding='ascii')
  packages.append(dict(rid=rid,version='9.0.2',url='https://github.com/Angel2mp3/AudioAuditor/releases/download/V3.0.0/'+filename,
                       sha256=checksum,bytes=target.stat().st_size,files={name:digest(path) for name,path in sorted(contents.items())}))
  print(rid,target.stat().st_size,checksum,flush=True)
 catalog=json.dumps(dict(schemaVersion=1,packages=packages),indent=2)+'\n'
 embedded=ROOT/'AudioAuditor.Core/Resources/ffmpeg-packages.json'
 if embedded.parent.is_dir():embedded.write_text(catalog,encoding='utf-8')
 (output/'ffmpeg-packages.json').write_text(catalog,encoding='utf-8')

if __name__=='__main__':
 parser=argparse.ArgumentParser(description=__doc__)
 parser.add_argument('--package-only',action='store_true',help='Verify sources and package already-built binaries.')
 args=parser.parse_args();verify_sources()
 if not args.package_only:build()
 package()
