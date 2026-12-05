"""Check of itch_sync.unity_materials: a model's .meta remap, a .mat's texture, a prefab variant's slot overrides.
python3 tests/unity-materials-check.py"""
import os, sys
sys.path.insert(0, os.path.join(os.path.dirname(__file__), '..', 'tools'))
from itch_sync import unity_materials
M, MAT, TEX, PF = 'a' * 32, 'b' * 32, 'c' * 32, 'd' * 32
paths = {M: 'Assets/Roof.fbx', MAT: 'Assets/Japan Roof.mat', TEX: 'Assets/Tiles.png', PF: 'Assets/Roof Variant.prefab'}
mats = {MAT: f'  m_TexEnvs:\n    - _BaseMap:\n        m_Texture: {{fileID: 2800000, guid: {TEX}, type: 3}}\n'}
metas = {M: f'  externalObjects:\n  - first:\n      type: UnityEngine:Material\n      assembly: UnityEngine.CoreModule\n      name: Wood\n    second: {{fileID: 2100000, guid: {MAT}, type: 2}}\n'}
prefab = ''.join(f'    - target: {{fileID: -75, guid: {M},\n        type: 3}}\n      propertyPath: m_Materials.Array.data[{i}]\n      value: \n'
                 f'      objectReference: {{fileID: 2100000, guid: {MAT}, type: 2}}\n' for i in (1,))
out = unity_materials(paths, mats, metas, {PF: prefab})
assert out['Assets/Roof.fbx']['Wood'] == {'base': 'Assets/Tiles.png'}, out
assert out['Assets/Roof.fbx']['@slots'] == [None, 'Japan Roof'], out
assert out['*']['Japan Roof'] == {'base': 'Assets/Tiles.png'}, out
print('unity materials: ok')
