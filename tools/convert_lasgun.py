"""Convert the supplied Lasgun OBJ and base color into Meitou's Ogre assets."""

from io import BytesIO
from math import dist
from pathlib import Path
from struct import pack, pack_into

from PIL import Image, ImageDraw


ROOT = Path(__file__).resolve().parents[1]
SOURCE = ROOT / "references" / "lasgun"
OUTPUT = ROOT / "mod" / "Lasgun"


def chunk(kind, payload):
    return pack("<HI", kind, len(payload) + 6) + payload


def convert_mesh():
    positions, normals, uvs = [], [], []
    vertices, indices, vertex_lookup = [], [], {}
    for line in (SOURCE / "lasgun.obj").read_text().splitlines():
        kind, *values = line.split() or [""]
        if kind == "v":
            x, y, z = map(float, values)
            # Point the OBJ's +X barrel toward Ogre +Z and put the grip near the origin.
            positions.append((-z * 30, (y + 0.025) * 30, (x + 0.10) * 30))
        elif kind == "vn":
            x, y, z = map(float, values)
            normals.append((-z, y, x))
        elif kind == "vt":
            u, v = map(float, values)
            uvs.append((u, 1 - v))
        elif kind == "f":
            face = []
            for corner in values:
                p, t, n = map(int, corner.split("/"))
                key = (p, t, n)
                if key not in vertex_lookup:
                    vertex_lookup[key] = len(vertices)
                    vertices.append((*positions[p - 1], *normals[n - 1], *uvs[t - 1]))
                face.append(vertex_lookup[key])
            for i in range(1, len(face) - 1):
                indices.extend((face[0], face[i], face[i + 1]))

    write_mesh("kenshi40k-lasgun.mesh", "Kenshi40K/Lasgun", vertices, indices)


def write_mesh(filename, material, vertices, indices):
    declaration = b"".join(
        chunk(0x5110, pack("<5H", 0, element_type, semantic, offset, 0))
        for element_type, semantic, offset in ((2, 1, 0), (2, 4, 12), (1, 7, 24))
    )
    vertex_data = b"".join(pack("<8f", *vertex) for vertex in vertices)
    geometry = chunk(
        0x5000,
        pack("<I", len(vertices))
        + chunk(0x5100, declaration)
        + chunk(0x5200, pack("<HH", 0, 32) + chunk(0x5210, vertex_data)),
    )
    submesh = chunk(
        0x4000,
        (material + "\n").encode("ascii")
        + pack("<?I?", False, len(indices), False)
        + pack(f"<{len(indices)}H", *indices)
        + geometry
        + chunk(0x4010, pack("<H", 4)),
    )
    axes = list(zip(*(vertex[:3] for vertex in vertices)))
    radius = max(dist(vertex[:3], (0, 0, 0)) for vertex in vertices)
    bounds = chunk(0x9000, pack("<7f", *map(min, axes), *map(max, axes), radius))
    mesh = pack("<H", 0x1000) + b"[MeshSerializer_v1.8]\n" + chunk(0x3000, b"\0" + submesh + bounds)
    (OUTPUT / filename).write_bytes(mesh)


def write_beam():
    # Four faces of a unit square tube, extending from the origin along +Z.
    corners = ((-0.5, -0.5), (0.5, -0.5), (0.5, 0.5), (-0.5, 0.5))
    vertices, indices = [], []
    for side, (x1, y1) in enumerate(corners):
        x2, y2 = corners[(side + 1) % len(corners)]
        nx, ny = y2 - y1, x1 - x2
        base = len(vertices)
        vertices.extend((
            (x1, y1, 0, nx, ny, 0, 0, 0),
            (x2, y2, 0, nx, ny, 0, 1, 0),
            (x2, y2, 1, nx, ny, 0, 1, 1),
            (x1, y1, 1, nx, ny, 0, 0, 1),
        ))
        indices.extend(base + offset for offset in (0, 1, 2, 0, 2, 3))
    write_mesh("kenshi40k-lasgun-beam.mesh", "Kenshi40K/LasgunBeam", vertices, indices)


def convert_texture():
    # Pillow's RGB DDS payload is uncompressed BGR. Write a full mip chain.
    with Image.open(SOURCE / "textures" / "Lasgun_Base_Color.png") as source:
        image = source.convert("RGB").resize((1024, 1024), Image.Resampling.LANCZOS)
    levels = []
    while True:
        stream = BytesIO()
        image.save(stream, format="DDS")
        levels.append(stream.getvalue())
        if image.size == (1, 1):
            break
        image = image.resize((image.width // 2, image.height // 2), Image.Resampling.LANCZOS)
    header = bytearray(levels[0][:128])
    pack_into("<I", header, 8, 0x2100F)  # DDSD_MIPMAPCOUNT plus required RGB flags
    pack_into("<I", header, 28, len(levels))
    pack_into("<I", header, 108, 0x401008)  # DDSCAPS_TEXTURE, COMPLEX and MIPMAP
    (OUTPUT / "kenshi40k-lasgun.dds").write_bytes(header + b"".join(level[128:] for level in levels))


def draw_cell_icon(name, indicator):
    image = Image.new("RGBA", (32, 64))
    draw = ImageDraw.Draw(image)
    draw.rounded_rectangle((7, 8, 24, 57), radius=3, fill="#343a37", outline="#a6aaa1", width=2)
    draw.rectangle((11, 5, 20, 10), fill="#8a8571")
    draw.rectangle((11, 16, 20, 28), fill=indicator)
    draw.line((11, 39, 20, 39), fill="#8a8571", width=2)
    draw.line((11, 44, 20, 44), fill="#8a8571", width=2)
    image.save(OUTPUT / f"kenshi40k-{name}.png")


if __name__ == "__main__":
    convert_mesh()
    convert_texture()
    write_beam()
    draw_cell_icon("power-cell", "#8bbba0")
    draw_cell_icon("overcharge-cell", "#f3a052")
