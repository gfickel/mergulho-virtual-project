"""Export the app's shark models as 3D-print-ready files.

For every shark FBX under Assets/Models this writes, into 3d_print/<slug>/:
  <slug>.stl          binary STL, millimetres, Z-up, resting on Z=0 (any slicer)
  <slug>.3mf          same mesh as 3MF (units embedded; Bambu/Prusa/Orca/Cura)
  <slug>.obj/.mtl     textured OBJ + <slug>_texture.jpg (full-colour printing)
  <slug>_preview.png  textured render of what was exported
and regenerates 3d_print/README.md with per-model stats.

The source models are rigged game assets, so the script poses each one in its
rest pose, drops parts that cannot print (the hammerhead's open teeth planes),
removes internal walls, fills holes, and scales nose-to-tail to --length-mm.
Every STL/3MF written is re-read and checked to be watertight.

Run headless (Blender 5.1+):
  blender -b --python tools/export_sharks_for_print.py -- [--length-mm 150] [--only tiger_shark]
or:
  make print-models
"""
import argparse
import inspect
import math
import os
import shutil
import struct
import sys
import xml.etree.ElementTree as ET
import zipfile
from collections import Counter, defaultdict

import bmesh
import bpy
from mathutils import Matrix, Vector
from mathutils.bvhtree import BVHTree

REPO = os.path.abspath(os.path.join(os.path.dirname(__file__), '..'))
MODELS = os.path.join(REPO, 'src/app/MergulhoVirtual/Assets/Models')
OUT = os.path.join(REPO, '3d_print')
MAX_TEXTURE_PX = 2048

# head_rot_z: rotation (degrees, about Z) that puts the shark's length on X with
# the nose toward +X. Measured from side/top renders of each FBX's rest pose.
SHARKS = [
    dict(slug='great_hammerhead_shark', pt='Tubarão-martelo', en='Great hammerhead shark',
         binomial='Sphyrna mokarran', fbx='great-hammerhead-shark/source/hammerhead.fbx',
         drop=['teeth'], head_rot_z=90,
         textures={'body_v3': 'great-hammerhead-shark/textures/Hammerhead_ColorMap.jpg',
                   'eye.003': 'great-hammerhead-shark/textures/Hammerhead_EyeColorMap.jpeg'},
         credit='Jer Bot / CC BY-NC (Sketchfab)'),
    dict(slug='tiger_shark', pt='Tubarão-tigre', en='Tiger shark',
         binomial='Galeocerdo cuvier', fbx='tiger-shark/source/tiger_shark.fbx',
         drop=[], head_rot_z=90,
         textures={'Tiger_shark': 'tiger-shark/Textures/TIGER_SHARK_COLOR.png'},
         credit='Ra_in_coat / CC BY 4.0 (Sketchfab)'),
    dict(slug='lemon_shark', pt='Tubarão-limão', en='Lemon shark',
         binomial='Negaprion brevirostris', fbx='lemon-shark/source/lemon_shark.fbx',
         drop=[], head_rot_z=90,
         textures={'Tiger_shark': 'lemon-shark/Textures/LEMON_SHARK_COLOR.png'},
         credit='chenukabro2k19 / CC BY 4.0 (Meshy)'),
    dict(slug='nurse_shark', pt='Tubarão-lixa', en='Nurse shark',
         binomial='Ginglymostoma cirratum', fbx='nurse_shark/source/nurse_shark.fbx',
         drop=[], head_rot_z=0,
         textures={'hit:NURSE': 'nurse_shark/Textures/NURSE_SHARK_COLOR.png'},
         credit='jgrabo20 / CC BY 4.0 (Sketchfab)'),
    dict(slug='caribbean_reef_shark', pt='Tubarão-bico-fino', en='Caribbean reef shark',
         binomial='Carcharhinus perezi', fbx='reef_shark/source/reef_shark.fbx',
         drop=[], head_rot_z=180,
         textures={'CRS Material': 'reef_shark/Textures/CRS Diffuse C.png',
                   'Diffuse Eye': 'reef_shark/Textures/BRTS Diffuse Map 15.png'},
         credit='DigitalLife3D / CC BY-NC 4.0 (Sketchfab)'),
]


# --------------------------------------------------------------------------- import

def patch_fbx_importer():
    """Blender 5.1's FBX importer sets light.cycles.cast_shadow, which no longer
    exists, and aborts on any FBX containing a light (nurse_shark.fbx has one)."""
    from io_scene_fbx import import_fbx
    if getattr(import_fbx, '_print_export_patched', False):
        return
    src = inspect.getsource(import_fbx.blen_read_light)
    bad = 'lamp.cycles.cast_shadow = lamp.use_shadow'
    if bad in src:
        exec(src.replace(bad, 'pass'), import_fbx.__dict__)
    import_fbx._print_export_patched = True


def load_shark_mesh(cfg):
    """Import the FBX in rest pose and merge its printable meshes (world space)
    into one bmesh. Returns (bmesh, [material names])."""
    bpy.ops.wm.read_factory_settings(use_empty=True)
    patch_fbx_importer()
    bpy.ops.import_scene.fbx(filepath=os.path.join(MODELS, cfg['fbx']))
    for arm in (o for o in bpy.data.objects if o.type == 'ARMATURE'):
        arm.data.pose_position = 'REST'
    dg = bpy.context.evaluated_depsgraph_get()

    bm = bmesh.new()
    mat_names = []
    for obj in sorted((o for o in bpy.data.objects if o.type == 'MESH'), key=lambda o: o.name):
        if obj.name in cfg['drop']:
            continue
        me = bpy.data.meshes.new_from_object(obj.evaluated_get(dg), depsgraph=dg)
        me.transform(obj.matrix_world)
        local = [m.name if m else 'default' for m in me.materials] or ['default']
        remap = []
        for name in local:
            if name not in mat_names:
                mat_names.append(name)
            remap.append(mat_names.index(name))
        for p in me.polygons:
            p.material_index = remap[min(p.material_index, len(remap) - 1)]
        # Keep only the first UV map, under a common name, so layers line up.
        while len(me.uv_layers) > 1:
            me.uv_layers.remove(me.uv_layers[-1])
        if me.uv_layers:
            me.uv_layers[0].name = 'UVMap'
        bm.from_mesh(me)
        bpy.data.meshes.remove(me)
    return bm, mat_names


# --------------------------------------------------------------------------- repair

def point_inside(bvh, p):
    """Parity ray test, majority vote over three skewed directions."""
    votes = 0
    for d in (Vector((0.31, 0.17, 0.93)), Vector((-0.72, 0.41, -0.56)), Vector((0.13, -0.97, 0.21))):
        d.normalize()
        origin, hits = p.copy(), 0
        for _ in range(1000):
            loc, _n, _i, _dist = bvh.ray_cast(origin, d)
            if loc is None:
                break
            hits += 1
            origin = loc + d * 1e-6
        votes += hits % 2
    return votes >= 2


def remove_internal_walls(bm):
    """Edges shared by 3+ faces mean an extra wall: e.g. the tiger/lemon eyes are
    closed bulbs welded into a hole in the head, so one eye cap faces inward.
    Split the surface into regions at those edges and delete the small regions
    that lie inside the rest of the mesh. Returns faces deleted."""
    multi = {e for e in bm.edges if len(e.link_faces) > 2}
    if not multi:
        return 0
    region = {}
    regions = []
    for f in bm.faces:
        if f in region:
            continue
        rid = len(regions)
        regions.append([f])
        region[f] = rid
        stack = [f]
        while stack:
            g = stack.pop()
            for e in g.edges:
                if e in multi:
                    continue
                for h in e.link_faces:
                    if h not in region:
                        region[h] = rid
                        regions[rid].append(h)
                        stack.append(h)
    largest = max(range(len(regions)), key=lambda r: len(regions[r]))
    touching = {region[f] for e in multi for f in e.link_faces} - {largest}
    doomed = []
    for rid in touching:
        faces = regions[rid]
        others = [f for f in bm.faces if region[f] != rid]
        verts = [v.co.copy() for v in bm.verts]
        idx = {v: i for i, v in enumerate(bm.verts)}
        bvh = BVHTree.FromPolygons(verts, [[idx[v] for v in f.verts] for f in others])
        probe = max(faces, key=lambda f: f.calc_area()).calc_center_median()
        if point_inside(bvh, probe):
            doomed.extend(faces)
    bmesh.ops.delete(bm, geom=doomed, context='FACES_ONLY')
    return len(doomed)


def remove_coincident_pairs(bm):
    """Triangles over the same three vertices. Opposite winding = a zero-thickness
    fold (the tiger/lemon eye quads fold over each other and triangulate into
    such pairs): delete both. Same winding = a duplicate: keep one."""
    groups = defaultdict(list)
    for f in bm.faces:
        groups[frozenset(f.verts)].append(f)
    doomed = []
    for faces in groups.values():
        if len(faces) < 2:
            continue
        if len({f.normal.dot(faces[0].normal) > 0 for f in faces}) > 1:
            doomed.extend(faces)
        else:
            doomed.extend(faces[1:])
    bmesh.ops.delete(bm, geom=doomed, context='FACES_ONLY')
    return len(doomed)


def delete_loose(bm):
    bmesh.ops.delete(bm, geom=[e for e in bm.edges if not e.link_faces], context='EDGES')
    bmesh.ops.delete(bm, geom=[v for v in bm.verts if not v.link_edges], context='VERTS')


def repair(bm, extent):
    stats = Counter()
    bmesh.ops.remove_doubles(bm, verts=bm.verts, dist=extent * 1e-7)
    stats['internal_faces_removed'] = remove_internal_walls(bm)
    for _ in range(4):
        delete_loose(bm)
        bmesh.ops.dissolve_degenerate(bm, edges=bm.edges, dist=extent * 1e-7)
        boundary = [e for e in bm.edges if e.is_boundary]
        stats['hole_edges_filled'] += len(boundary)
        if boundary:
            bmesh.ops.holes_fill(bm, edges=boundary, sides=0)
        bmesh.ops.recalc_face_normals(bm, faces=bm.faces)
        bmesh.ops.triangulate(bm, faces=bm.faces)
        bm.normal_update()
        removed = remove_coincident_pairs(bm)
        stats['folded_faces_removed'] += removed
        if not removed and not any(e.is_boundary or len(e.link_faces) > 2 for e in bm.edges):
            break
    delete_loose(bm)
    return stats


# --------------------------------------------------------------------------- place

def place(bm, cfg, length_mm):
    """Length on X, nose to +X, dorsal up, scaled to length_mm, centred, on Z=0."""
    bmesh.ops.rotate(bm, verts=bm.verts, cent=Vector(),
                     matrix=Matrix.Rotation(math.radians(cfg['head_rot_z']), 3, 'Z'))
    span = [max(v.co[i] for v in bm.verts) - min(v.co[i] for v in bm.verts) for i in range(3)]
    if span[0] < max(span):
        raise RuntimeError(f"{cfg['slug']}: length is not on X after head_rot_z (extents {span}); fix head_rot_z")
    s = length_mm / span[0]
    bmesh.ops.scale(bm, verts=bm.verts, vec=(s, s, s))
    lo = Vector([min(v.co[i] for v in bm.verts) for i in range(3)])
    hi = Vector([max(v.co[i] for v in bm.verts) for i in range(3)])
    bmesh.ops.translate(bm, verts=bm.verts, vec=Vector(((-(lo.x + hi.x) / 2), -(lo.y + hi.y) / 2, -lo.z)))
    return hi - lo


PRINT_LENGTHS = (150, 200, 250)
THIN_MM = 0.8  # about two perimeters with a 0.4 mm FDM nozzle


def thickness_report(bm, length_mm):
    """Area-weighted % of surface thinner than THIN_MM when the model is printed
    at each of PRINT_LENGTHS, from a ray cast inward from every face.
    (Thickness scales linearly with print length.)"""
    bm.normal_update()
    bvh = BVHTree.FromBMesh(bm)
    total = 0.0
    thin = Counter()
    for f in bm.faces:
        a = f.calc_area()
        n = f.normal
        loc, _n, _i, dist = bvh.ray_cast(f.calc_center_median() - n * 1e-4, -n)
        t = dist if loc is not None else math.inf
        total += a
        for L in PRINT_LENGTHS:
            if t * L / length_mm < THIN_MM:
                thin[L] += a
    return {L: 100.0 * thin[L] / total for L in PRINT_LENGTHS}


def shell_count(bm):
    seen, shells = set(), 0
    for v in bm.verts:
        if v in seen:
            continue
        shells += 1
        stack = [v]
        seen.add(v)
        while stack:
            x = stack.pop()
            for e in x.link_edges:
                y = e.other_vert(x)
                if y not in seen:
                    seen.add(y)
                    stack.append(y)
    return shells


# --------------------------------------------------------------------------- write

def esc(s):
    return s.replace('&', '&amp;').replace('<', '&lt;').replace('>', '&gt;').replace('"', '&quot;')


def write_3mf(path, bm, cfg):
    verts = ''.join(f'<vertex x="{v.co.x:.4f}" y="{v.co.y:.4f}" z="{v.co.z:.4f}"/>' for v in bm.verts)
    bm.verts.index_update()
    tris = ''.join(f'<triangle v1="{f.verts[0].index}" v2="{f.verts[1].index}" v3="{f.verts[2].index}"/>'
                   for f in bm.faces)
    title = f"{cfg['en']} ({cfg['binomial']})"
    model = (
        '<?xml version="1.0" encoding="UTF-8"?>\n'
        '<model unit="millimeter" xml:lang="en-US" '
        'xmlns="http://schemas.microsoft.com/3dmanufacturing/core/2015/02">'
        f'<metadata name="Title">{esc(title)}</metadata>'
        f'<metadata name="Designer">{esc(cfg["credit"].split(" / ")[0])}</metadata>'
        f'<metadata name="LicenseTerms">{esc(cfg["credit"])}</metadata>'
        '<metadata name="Application">Mergulho Virtual tools/export_sharks_for_print.py</metadata>'
        f'<resources><object id="1" type="model" name="{esc(cfg["slug"])}"><mesh>'
        f'<vertices>{verts}</vertices><triangles>{tris}</triangles>'
        '</mesh></object></resources><build><item objectid="1"/></build></model>')
    with zipfile.ZipFile(path, 'w', zipfile.ZIP_DEFLATED) as z:
        z.writestr('[Content_Types].xml',
                   '<?xml version="1.0" encoding="UTF-8"?>\n'
                   '<Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">'
                   '<Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>'
                   '<Default Extension="model" ContentType="application/vnd.ms-package.3dmanufacturing-3dmodel+xml"/>'
                   '</Types>')
        z.writestr('_rels/.rels',
                   '<?xml version="1.0" encoding="UTF-8"?>\n'
                   '<Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">'
                   '<Relationship Target="/3D/3dmodel.model" Id="rel0" '
                   'Type="http://schemas.microsoft.com/3dmanufacturing/2013/01/3dmodel"/></Relationships>')
        z.writestr('3D/3dmodel.model', model)


def export_texture(src_rel, dst):
    img = bpy.data.images.load(os.path.join(MODELS, src_rel))
    w, h = img.size
    if max(w, h) > MAX_TEXTURE_PX:
        k = MAX_TEXTURE_PX / max(w, h)
        img.scale(max(1, round(w * k)), max(1, round(h * k)))
    # Image.save writes the pixels as-is (save_render would apply the scene's AgX view transform).
    img.file_format = 'JPEG'
    img.save(filepath=dst, quality=92)
    bpy.data.images.remove(img)
    return bpy.data.images.load(dst)


def build_object(bm, cfg, mat_names, outdir):
    me = bpy.data.meshes.new(cfg['slug'])
    bm.to_mesh(me)
    obj = bpy.data.objects.new(cfg['slug'], me)
    bpy.context.scene.collection.objects.link(obj)
    # Keep only materials that faces use; the most-used one is the body.
    use = Counter(p.material_index for p in me.polygons)
    order = [i for i, _ in use.most_common()]
    compact = {old: new for new, old in enumerate(order)}
    for p in me.polygons:
        p.material_index = compact[p.material_index]
    tex_files = []
    for new, old in enumerate(order):
        name = mat_names[old]
        role = 'body' if new == 0 else ('eye' if 'eye' in name.lower() else f'part{new}')
        mat = bpy.data.materials.new(f"{cfg['slug']}_{role}")
        if mat.node_tree is None:
            mat.use_nodes = True
        nt = mat.node_tree
        bsdf = next(n for n in nt.nodes if n.type == 'BSDF_PRINCIPLED')
        bsdf.inputs['Roughness'].default_value = 0.6
        src = cfg['textures'].get(name)
        if src is None:
            raise RuntimeError(f"{cfg['slug']}: no texture mapped for material {name!r}")
        if src:
            suffix = '' if role == 'body' else f'_{role}'
            fname = f"{cfg['slug']}{suffix}_texture.jpg"
            tex = nt.nodes.new('ShaderNodeTexImage')
            tex.image = export_texture(src, os.path.join(outdir, fname))
            nt.links.new(tex.outputs['Color'], bsdf.inputs['Base Color'])
            nt.nodes.active = tex
            tex_files.append(fname)
        me.materials.append(mat)
    return obj, tex_files


def render_preview(obj, path, dims):
    sc = bpy.context.scene
    sc.render.engine = 'BLENDER_WORKBENCH'
    sc.view_settings.view_transform = 'Standard'
    sh = sc.display.shading
    sh.light = 'STUDIO'
    sh.color_type = 'TEXTURE'
    sh.show_cavity = True
    sh.background_type = 'VIEWPORT'
    sc.render.film_transparent = False
    sc.render.resolution_x, sc.render.resolution_y = 1200, 700
    sc.render.image_settings.file_format = 'PNG'
    sc.world = sc.world or bpy.data.worlds.new('w')
    cam = bpy.data.objects.new('cam', bpy.data.cameras.new('cam'))
    sc.collection.objects.link(cam)
    sc.camera = cam
    centre = Vector((0, 0, dims.z / 2))
    cam.location = centre + Vector((0.35, -1.0, 0.45)).normalized() * dims.x * 1.85
    cam.rotation_euler = (centre - cam.location).to_track_quat('-Z', 'Y').to_euler()
    cam.data.lens = 50
    sc.render.filepath = path
    bpy.ops.render.render(write_still=True)


# --------------------------------------------------------------------------- verify files

def check_manifold(tris):
    """tris: list of (a, b, c) vertex ids. Watertight + consistently oriented
    means every directed edge appears once and its reverse appears once."""
    directed = Counter()
    for a, b, c in tris:
        for e in ((a, b), (b, c), (c, a)):
            directed[e] += 1
    dup = sum(1 for n in directed.values() if n > 1)
    unmatched = sum(1 for (a, b) in directed if (b, a) not in directed)
    return dup, unmatched


def signed_volume(pts, tris):
    v = 0.0
    for a, b, c in tris:
        v += Vector(pts[a]).dot(Vector(pts[b]).cross(Vector(pts[c])))
    return v / 6.0


def verify_stl(path):
    with open(path, 'rb') as fh:
        data = fh.read()
    n = struct.unpack_from('<I', data, 80)[0]
    assert len(data) == 84 + 50 * n, 'truncated STL'
    ids, pts, tris = {}, [], []
    for i in range(n):
        vals = struct.unpack_from('<12f', data, 84 + 50 * i)
        tri = []
        for k in range(3):
            p = vals[3 + 3 * k: 6 + 3 * k]
            if p not in ids:
                ids[p] = len(pts)
                pts.append(p)
            tri.append(ids[p])
        tris.append(tuple(tri))
    dup, unmatched = check_manifold(tris)
    lo = [min(p[i] for p in pts) for i in range(3)]
    hi = [max(p[i] for p in pts) for i in range(3)]
    return dict(tris=n, dup=dup, unmatched=unmatched, volume=signed_volume(pts, tris),
                dims=[hi[i] - lo[i] for i in range(3)], zmin=lo[2])


def verify_3mf(path):
    ns = {'m': 'http://schemas.microsoft.com/3dmanufacturing/core/2015/02'}
    with zipfile.ZipFile(path) as z:
        names = set(z.namelist())
        assert {'[Content_Types].xml', '_rels/.rels', '3D/3dmodel.model'} <= names
        root = ET.fromstring(z.read('3D/3dmodel.model'))
    assert root.get('unit') == 'millimeter'
    pts = [(float(v.get('x')), float(v.get('y')), float(v.get('z'))) for v in root.iterfind('.//m:vertex', ns)]
    tris = [(int(t.get('v1')), int(t.get('v2')), int(t.get('v3'))) for t in root.iterfind('.//m:triangle', ns)]
    degenerate = sum(1 for t in tris if len(set(t)) < 3)
    dup, unmatched = check_manifold(tris)
    return dict(tris=len(tris), dup=dup, unmatched=unmatched, degenerate=degenerate,
                volume=signed_volume(pts, tris))


# --------------------------------------------------------------------------- main

def export_one(cfg, length_mm):
    outdir = os.path.join(OUT, cfg['slug'])
    if os.path.isdir(outdir):
        shutil.rmtree(outdir)
    os.makedirs(outdir)

    bm, mat_names = load_shark_mesh(cfg)
    extent = max((Vector([max(v.co[i] for v in bm.verts) - min(v.co[i] for v in bm.verts) for i in range(3)])))
    stats = repair(bm, extent)
    dims = place(bm, cfg, length_mm)
    stats['dims'] = dims
    stats['shells'] = shell_count(bm)
    stats['tris'] = len(bm.faces)
    stats['thin'] = thickness_report(bm, length_mm)
    stats['volume_cm3'] = bm.calc_volume(signed=True) / 1000.0

    stl = os.path.join(outdir, cfg['slug'] + '.stl')
    tmf = os.path.join(outdir, cfg['slug'] + '.3mf')
    obj_path = os.path.join(outdir, cfg['slug'] + '.obj')
    write_3mf(tmf, bm, cfg)
    # Drop the imported FBX objects so only the print mesh is in the scene.
    for o in list(bpy.data.objects):
        bpy.data.objects.remove(o)
    obj, tex_files = build_object(bm, cfg, mat_names, outdir)
    bm.free()

    bpy.ops.object.select_all(action='DESELECT')
    obj.select_set(True)
    bpy.context.view_layer.objects.active = obj
    bpy.ops.wm.stl_export(filepath=stl, export_selected_objects=True, ascii_format=False,
                          global_scale=1.0, use_scene_unit=False, forward_axis='Y', up_axis='Z')
    bpy.ops.wm.obj_export(filepath=obj_path, export_selected_objects=True, forward_axis='Y', up_axis='Z',
                          export_materials=True, path_mode='STRIP', export_uv=True, export_normals=True,
                          export_triangulated_mesh=True, export_animation=False, export_colors=False)
    render_preview(obj, os.path.join(outdir, cfg['slug'] + '_preview.png'), dims)

    stats['stl'] = verify_stl(stl)
    stats['3mf'] = verify_3mf(tmf)
    stats['tex_files'] = tex_files
    stats['mat_names'] = mat_names
    return stats


def fmt_report(cfg, st):
    t = st['thin']
    return (f"REPORT {cfg['slug']}: tris={st['tris']} shells={st['shells']} "
            f"dims={st['dims'].x:.1f}x{st['dims'].y:.1f}x{st['dims'].z:.1f}mm vol={st['volume_cm3']:.1f}cm3 "
            f"internal_removed={st['internal_faces_removed']} holes_filled={st['hole_edges_filled']} "
            f"thin<{THIN_MM}mm " + ' '.join(f"@{L}mm={t[L]:.1f}%" for L in PRINT_LENGTHS) + ' '
            f"mats={st['mat_names']} tex={st['tex_files']} | STL {st['stl']} | 3MF {st['3mf']}")


NOTES = {
    'great_hammerhead_shark': "Teeth removed: they were 85 open, paper-thin planes that cannot print. "
                              "The eyes are separate closed shells overlapping the head; slicers merge them automatically. "
                              "The flat hammer and fins are the thinnest of the set: print this one larger.",
    'tiger_shark': "Each eye was a closed bulb welded into the head with an internal wall plus a folded face pair; "
                   "both were removed, so the mesh is a single watertight shell.",
    'lemon_shark': "**Same base mesh as the tiger shark** (only the texture differs), so the STL/3MF shapes are "
                   "near-identical; the coloured OBJ is where it differs. Eye cleanup as for the tiger shark.",
    'nurse_shark': "Clean source mesh; no repairs needed. Barbels under the snout are very fine and may not survive FDM at small sizes.",
    'caribbean_reef_shark': "Highest-detail model of the set (scan-derived); clean source mesh, no repairs needed. "
                            "The app lists this asset as *tubarão-bico-fino*; the source model is a Caribbean reef shark.",
}


def write_readme(results, length_mm):
    rows, sections, thin_rows = [], [], []
    for cfg, st in results:
        d = st['dims']
        rows.append(f"| [{cfg['slug']}/]({cfg['slug']}/) | {cfg['en']} — *{cfg['binomial']}* | {cfg['pt']} | "
                    f"{d.x:.0f} × {d.y:.0f} × {d.z:.0f} | {st['tris']:,} | {st['volume_cm3']:.1f} | {cfg['credit']} |")
        thin_rows.append(f"| {cfg['en']} | " + ' | '.join(f"{st['thin'][L]:.0f}%" for L in PRINT_LENGTHS) + ' |')
        sections.append(
            f"### {cfg['en']} — `{cfg['slug']}/`\n\n"
            f"![{cfg['en']}]({cfg['slug']}/{cfg['slug']}_preview.png)\n\n"
            f"- {NOTES[cfg['slug']]}\n"
            f"- Model: {cfg['credit']}\n")
    readme = f"""# Shark models for 3D printing

Print-ready exports of every shark the Mergulho Virtual app ships (`src/app/MergulhoVirtual/Assets/Models/`).
Generated by [`tools/export_sharks_for_print.py`](../tools/export_sharks_for_print.py) — regenerate with `make print-models`
(or `make print-models LENGTH_MM=200` for a different size). Do not hand-edit these files; edit the script.

## Files in each folder

| File | Use it for |
|---|---|
| `<name>.3mf` | **Start here.** Modern slicers (Bambu Studio, PrusaSlicer, OrcaSlicer, Cura). Units (mm) are stored in the file, so it always opens at the right size. |
| `<name>.stl` | Any slicer or print service — the universal format. Units are millimetres. |
| `<name>.obj` + `.mtl` + `_texture.jpg` | Full-colour printing (colour print services, colour-capable printers) and painting reference. Keep the three files together. |
| `<name>_preview.png` | What the export looks like. |

All files share one mesh: closed (watertight), outward-facing normals, **Z-up, belly down, resting on Z = 0**, nose toward +X,
**{length_mm:g} mm nose-to-tail**. Scale freely in the slicer — every model is the same length, so a set prints at a uniform size.

## Models

| Folder | Species | Nome (pt-BR) | Size L × W × H (mm) | Triangles | Volume (cm³) | Model credit / licence |
|---|---|---|---|---|---|---|
{chr(10).join(rows)}

⚠️ **Licences.** These are third-party Sketchfab/Meshy models. CC BY models may be printed and shared if the author is credited.
The two **CC BY-NC** models (great hammerhead, Caribbean reef shark) must not be printed for sale or used commercially.

## Printing tips

- **Supports are required** in the upright pose: the pectoral fins and the lower tail lobe hang below the belly.
  Tree/organic supports come off sharks most cleanly. Printing on its side is an alternative, at the cost of supports under the dorsal fin.
- **Fins are thin — size matters.** Share of each model's surface thinner than {THIN_MM} mm (about two perimeters
  with a 0.4 mm FDM nozzle) when printed at each nose-to-tail length:

  | Model | {' | '.join(f'{L} mm' for L in PRINT_LENGTHS)} |
  |---|{'---|' * len(PRINT_LENGTHS)}
  {(chr(10) + '  ').join(thin_rows)}

  Fin tips always taper to nothing, so a few percent is normal. Above ~10%, expect ragged fin edges on FDM:
  scale up, use a 0.2 mm nozzle, or print in resin for crisp fins.
- The models are solid; for resin, hollow them in the slicer (Lychee/Chitubox/PrusaSlicer SLA) and add drain holes to save resin.
- The OBJ is Z-up like the STL (the 3D-printing convention). Generic 3D viewers assume Y-up and show it lying on its side.

## Per-model notes

{chr(10).join(sections)}"""
    with open(os.path.join(OUT, 'README.md'), 'w') as fh:
        fh.write(readme)


def main():
    argv = sys.argv[sys.argv.index('--') + 1:] if '--' in sys.argv else []
    ap = argparse.ArgumentParser()
    ap.add_argument('--length-mm', type=float, default=150.0)
    ap.add_argument('--only', default=None, help='slug of a single shark to export')
    args = ap.parse_args(argv)

    os.makedirs(OUT, exist_ok=True)
    results, failures = [], []
    for cfg in SHARKS:
        if args.only and cfg['slug'] != args.only:
            continue
        st = export_one(cfg, args.length_mm)
        results.append((cfg, st))
        print(fmt_report(cfg, st), flush=True)
        for fmt in ('stl', '3mf'):
            v = st[fmt]
            if v['dup'] or v['unmatched'] or v['volume'] <= 0 or v.get('degenerate'):
                failures.append(f"{cfg['slug']}.{fmt}: {v}")
    if not args.only:
        write_readme(results, args.length_mm)
    if failures:
        print('NOT WATERTIGHT:\n  ' + '\n  '.join(failures), flush=True)
        sys.exit(1)
    print(f'OK: {len(results)} models written to {OUT}', flush=True)


if __name__ == '__main__':
    main()
