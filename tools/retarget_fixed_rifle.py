"""Run with Blender in background on references/Kenshi40K Bolter Retarget.blend."""

import csv
import math
import struct
from pathlib import Path

import bpy

ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / 'references/Animation GaspFix/_FixedRifle'
OUTPUT = ROOT / 'mod/Bolter'
FPS = 30


def chunk(tag, payload):
    return struct.pack('<HI', tag, len(payload) + 6) + payload


def skeleton_parts(path):
    data = path.read_bytes()
    start = data.index(b'\n') + 1
    prefix = bytearray(data[:start])
    handles = {}
    while start < len(data):
        tag, length = struct.unpack_from('<HI', data, start)
        if tag == 0x2000:
            end = data.index(b'\n', start + 6)
            length += end - (start + 6) + 1
            handles[data[start + 6:end].decode()] = struct.unpack_from('<H', data, end + 1)[0]
        if length < 6 or start + length > len(data):
            raise ValueError(f'Invalid skeleton chunk at {start}')
        if tag in (0x1010, 0x2000, 0x3000):
            prefix.extend(data[start:start + length])
        start += length
    return prefix, handles


def local_rotation(bone):
    matrix = bone.matrix
    if bone.parent:
        matrix = bone.parent.matrix.inverted_safe() @ matrix
    return matrix.to_quaternion().normalized()


def rest_local_rotation(bone):
    matrix = bone.matrix_local
    if bone.parent:
        matrix = bone.parent.matrix_local.inverted_safe() @ matrix
    return matrix.to_quaternion().normalized()


def sample_reference(scene, source, target):
    fitted = bpy.data.actions['kenshi40k_bolter_lowready_female']
    target.animation_data.action = fitted
    frames = []
    for frame in range(1, 76):
        scene.frame_set(frame)
        frames.append((
            {bone.name: local_rotation(bone) for bone in source.pose.bones},
            {bone.name: bone.matrix_basis.copy() for bone in target.pose.bones},
        ))
    return frames


def main():
    scene = bpy.context.scene
    target = bpy.data.objects['Kenshi Female - Target rig']
    reference = bpy.data.objects['GaspFix - Source run rig']
    fitted = sample_reference(scene, reference, target)
    # Only the source FBX needs evaluation while sampling the library.
    for obj in list(scene.objects):
        if obj != target:
            bpy.data.objects.remove(obj, do_unlink=True)
    target.animation_data_clear()
    prefix, handles = skeleton_parts(OUTPUT / 'kenshi40k-bolter-carry-female.skeleton')
    mapping = {
        'Pelvis': 'pelvis', 'Spine': 'spine_01', 'Spine1': 'spine_03',
        'Spine2': 'spine_05', 'Neck': 'neck_01', 'Head': 'head',
    }
    for target_side, source_side in [('L', 'l'), ('R', 'r')]:
        for target_bone, source_bone in [
            ('Thigh', 'thigh'), ('Calf', 'calf'), ('Foot', 'foot'), ('Toe0', 'ball'),
            ('Clavicle', 'clavicle'), ('UpperArm', 'upperarm'),
            ('Forearm', 'lowerarm'), ('Hand', 'hand'),
        ]:
            mapping[f'{target_side} {target_bone}'] = f'{source_bone}_{source_side}'
    mapping = {f'Bip01 {name}': source for name, source in mapping.items()}
    clips = sorted(path for path in SOURCE.rglob('*') if path.suffix.lower() == '.fbx')
    if len(clips) != 879:
        raise ValueError(f'Expected 879 reference FBXs, found {len(clips)}')
    index = []
    for path in clips:
        before = set(bpy.data.objects)
        bpy.ops.import_scene.fbx(filepath=str(path))
        imported = set(bpy.data.objects) - before
        source = next(obj for obj in imported if obj.type == 'ARMATURE')
        action = source.animation_data.action
        start, end = action.frame_range
        count = max(1, math.ceil(end - start))
        duration = count / FPS
        name = 'k40k_' + path.stem.removeprefix('M_Neutral_').removesuffix('_Rifle').lower()
        tracks = {key: bytearray() for key in mapping}
        tracks['Bip01 Prop2'] = bytearray()
        for sample in range(count + 1):
            frame = min(end, start + sample)
            scene.frame_set(int(frame), subframe=frame % 1)
            source_fit, target_fit = fitted[round(sample / count * (len(fitted) - 1))]
            for key, track in tracks.items():
                position = (0, 0, 0)
                if key == 'Bip01 Prop2':
                    rotation = target_fit[key].to_quaternion()
                    position = target_fit[key].translation
                else:
                    bone = source.pose.bones[mapping[key]]
                    target_bone = target.data.bones[key]
                    upper = any(part in key for part in ('Clavicle', 'UpperArm', 'Forearm', 'Hand'))
                    baseline = source_fit[bone.name] if upper else rest_local_rotation(bone.bone)
                    delta = baseline.inverted() @ local_rotation(bone)
                    basis = target_bone.matrix_local.to_quaternion().inverted() @ bone.bone.matrix_local.to_quaternion()
                    rotation = basis @ delta @ basis.inverted()
                    if upper:
                        rotation = target_fit[key].to_quaternion() @ rotation
                rotation.normalize()
                track.extend(chunk(0x4110, struct.pack('<8f', sample / FPS, rotation.x,
                                                        rotation.y, rotation.z, rotation.w, *position)))
        payload = bytearray(name.encode() + b'\n' + struct.pack('<f', duration))
        for key, track in tracks.items():
            payload.extend(chunk(0x4100, struct.pack('<H', handles[key]) + track))
        prefix.extend(chunk(0x4000, payload))
        index.append((name, path.relative_to(SOURCE).as_posix(), f'{duration:.6f}'))
        for obj in imported:
            bpy.data.objects.remove(obj, do_unlink=True)
        if action.users == 0:
            bpy.data.actions.remove(action)
    with (OUTPUT / 'kenshi40k-fixed-rifle-index.tsv').open('w', encoding='utf-8', newline='') as file:
        writer = csv.writer(file, delimiter='\t')
        writer.writerow(('clip', 'source', 'seconds'))
        writer.writerows(index)
    (OUTPUT / 'kenshi40k-fixed-rifle-female.skeleton').write_bytes(prefix)
    print(f'Retargeted {len(index)} clips')


main()
