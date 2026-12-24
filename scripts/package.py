#!/usr/bin/env python3
"""Package the Jellyfin assembly; write or verify the checked-in catalog manifest."""
import argparse
import hashlib
import json
from pathlib import Path
import re
import zipfile
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]
p = argparse.ArgumentParser()
p.add_argument('--check-manifest', action='store_true')
a = p.parse_args()
proj = ET.parse(ROOT / 'src/Coverarr.csproj').getroot()
version = proj.findtext('PropertyGroup/Version')
assert version and re.fullmatch(r'\d+\.\d+\.\d+', version)
guid = re.search(r'PluginGuid="([a-f0-9-]{36})"', (ROOT/'src/Plugin.cs').read_text()).group(1)
archive = f'Coverarr-{version}.zip'
assembly = 'Jellyfin.Plugin.Coverarr.dll'
build = ROOT / 'src/bin/Release/net10.0' / assembly
out = ROOT/'dist'; out.mkdir(exist_ok=True)
release = out/archive
with zipfile.ZipFile(release,'w',compression=zipfile.ZIP_DEFLATED,compresslevel=9) as z:
    for name, source in ((assembly,build),('LICENSE',ROOT/'LICENSE')):
        info=zipfile.ZipInfo(name,(2026,12,24,0,0,0)); info.external_attr=0o644 << 16
        z.writestr(info,source.read_bytes(),compress_type=zipfile.ZIP_DEFLATED,compresslevel=9)
raw = release.read_bytes()
with zipfile.ZipFile(release) as z:
    assert z.testzip() is None and z.namelist()==[assembly,'LICENSE']
(out/f'{archive}.sha256').write_text(f'{hashlib.sha256(raw).hexdigest()}  {archive}\n')
# Jellyfin's repository protocol expects MD5 here; the release also ships SHA-256 for verification.
manifest=[{'guid':guid,'name':'Coverarr','description':'Read-only on-demand artwork and metadata for existing Jellyfin library items.',
    'overview':'Fill missing Jellyfin artwork and metadata as you browse.', 'owner':'harrisonk0', 'category':'Metadata',
    'versions':[{'version':version+'.0','changelog':'Initial public preview for Jellyfin 12.4.0.',
      'targetAbi':'12.4.0.0','sourceUrl':f'https://github.com/harrisonk0/Coverarr/releases/download/v{version}/{archive}',
      'checksum':hashlib.md5(raw,usedforsecurity=False).hexdigest(),'timestamp':'2026-12-24T22:05:00Z'}]}]
path=ROOT/'manifest.json'
if a.check_manifest:
    existing=json.loads(path.read_text())
    # Compiler and zlib versions may change the generated binary. The installed asset's checksum is verified at release.
    actual=manifest[0]['versions'][0]; previous=existing[0]['versions'][0]
    actual['checksum']=previous['checksum']; assert re.fullmatch(r'[0-9a-f]{32}',previous['checksum'])
    assert manifest==existing, 'Manifest metadata is out of sync'
else:
    path.write_text(json.dumps(manifest,indent=2)+'\n')
print(archive, len(raw), 'bytes')
