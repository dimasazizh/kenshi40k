"""Fit the Bolter travel poses in Kenshi skeleton space (Y up, +Z forward)."""

from math import radians, sin, cos, sqrt
import struct

from mathutils import Matrix, Quaternion, Vector


def fit_travel_frame(parent, rest_pos, rest_rot, bind_world, pose, translations):
    def world(name):
        p = rest_pos[name] + translations.get(name, Vector())
        q = rest_rot[name] @ pose.get(name, Quaternion())
        if name in parent:
            origin, basis = world(parent[name])
            return origin + basis @ p, basis @ q
        return p, q

    def orient(name, q):
        parent_q = world(parent[name])[1]
        pose[name] = (rest_rot[name].inverted() @ parent_q.inverted() @ q).normalized()

    def arm(side, goal, hand_q):
        shoulder, elbow, wrist = ['Bip01 ' + side + ' ' + part for part in ('UpperArm', 'Forearm', 'Hand')]
        a, qa = world(shoulder)
        b, _ = world(elbow)
        c, _ = world(wrist)
        upper, lower = (b-a).length, (c-b).length
        direction = (goal-a).normalized()
        reach = min(max((goal-a).length, abs(upper-lower)+0.001), upper+lower-0.001)
        along = (reach*reach + upper*upper - lower*lower) / (2*reach)
        # Bend outward and down, including when the reference elbow crosses the torso.
        pole = lateral * (1 if side == 'L' else -1) - up
        bend = (pole - direction * pole.dot(direction)).normalized()
        elbow_goal = a + along*direction + sqrt(max(0, upper*upper-along*along))*bend
        orient(shoulder, (b-a).rotation_difference(elbow_goal-a) @ qa)
        b, qb = world(elbow)
        c, _ = world(wrist)
        orient(elbow, (c-b).rotation_difference(a + reach*direction - b) @ qb)
        orient(wrist, hand_q)

    up = Vector((0, 1, 0))
    left = world('Bip01 L UpperArm')[0]
    right = world('Bip01 R UpperArm')[0]
    lateral = left-right
    lateral.y = 0
    lateral.normalize()
    forward = lateral.cross(up)
    center = (left+right)*0.5
    span = (left-right).length
    # Grip just right of the sternum. The bore crosses the midline as it tips down.
    grip = center + span*(-0.32*lateral + 0.32*forward - 0.82*up)
    horizontal = (forward + 0.30*lateral).normalized()
    bore = cos(radians(28))*horizontal - sin(radians(28))*up
    down = -sin(radians(28))*horizontal - cos(radians(28))*up
    weapon_q = Matrix((down, bore, down.cross(bore))).transposed().to_quaternion()
    prop = 'Bip01 Prop2'
    old_p, old_q = world(prop)
    turn = weapon_q @ old_q.inverted()
    wrist, wrist_q = world('Bip01 R Hand')
    left_q = world('Bip01 L Hand')[1]
    arm('R', grip + turn @ (wrist-old_p), turn @ wrist_q)
    # Use the achieved attachment transform so the support wrist also follows on reach limits.
    p, q = world(prop)
    arm('L', p + q @ Vector((0.45, 2.60, 0.15)), turn @ left_q)
    for name in ('Bip01 Neck', 'Bip01 Head'):
        animated = world(name)[1]
        orient(name, bind_world[name].slerp(animated, 0.20))


def fit_travel_tracks(tracks, parents, positions, rotations, world_bind):
    stride = struct.calcsize('<HI8f')
    for offset in range(0, len(next(iter(tracks.values()))), stride):
        pose, translations = {}, {}
        for name, track in tracks.items():
            x, y, z, w, tx, ty, tz = struct.unpack_from('<7f', track, offset+10)
            pose[name] = Quaternion((w, x, y, z))
            translations[name] = Vector((tx, ty, tz))
        fit_travel_frame(parents, positions, rotations, world_bind, pose, translations)
        for name, rotation in pose.items():
            struct.pack_into('<4f', tracks[name], offset+10, rotation.x, rotation.y, rotation.z, rotation.w)
