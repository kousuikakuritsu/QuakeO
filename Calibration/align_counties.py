"""Rebuild QuakeO's county overlay from the original TopoJSON and province GeoJSON.

Run offline with Python 3, NumPy and Shapely >= 2.1 (GEOS >= 3.12).
"""
from collections import defaultdict
from pathlib import Path
import json

import numpy as np
import shapely as shp
from shapely.geometry import Polygon, shape

DATA = Path(__file__).resolve().parents[1] / "Data"
OUTPUT = DATA / "xian_quanguo.aligned.json"
GRID = 1e-6  # Same precision as the province GeoJSON.
# Robust point-to-line fit of the original county outlines to the province map.
OFFSET = (-0.129, -0.12935)


def polygons(geometry):
    if geometry.is_empty:
        return
    if geometry.geom_type == "Polygon":
        yield geometry
    elif hasattr(geometry, "geoms"):
        for child in geometry.geoms:
            yield from polygons(child)


def valid_area(geometry):
    if not geometry.is_valid:
        geometry = shp.make_valid(geometry)
    return shp.set_precision(shp.union_all(list(polygons(geometry))), GRID)


def province_of(code):
    return "46" if code in ("xisha_", "nansha") else code[:2]


def read_counties(topology, offset=None):
    transform = topology["transform"]
    origin = np.array(transform["translate"]) + (offset or (0, 0))
    arcs = [np.cumsum(a, axis=0) * transform["scale"] + origin for a in topology["arcs"]]

    def ring(indices):
        # Negative references use the one's complement of a reversed arc.
        return np.concatenate([(arcs[i] if i >= 0 else arcs[~i][::-1])[:-1] for i in indices])

    properties, pieces = {}, defaultdict(list)
    for feature in topology["objects"]["xian_quanguo"]["geometries"]:
        props = feature["properties"]
        code = str(props["QUHUADAIMA"])
        if code == "daodian":
            code = props["NAME"]
        properties.setdefault(code, props)
        parts = feature["arcs"] if feature["type"] == "MultiPolygon" else [feature["arcs"]]
        for part in parts:
            outer, *holes = [ring(indices) for indices in part]
            area = Polygon(outer, holes)
            pieces[code].append(valid_area(area) if offset else area)
    if offset is None:
        # Check the generated rings as-is, without repairing invalid output.
        return properties, {k: shp.MultiPolygon(v) for k, v in pieces.items()}
    return properties, {k: shp.union_all(v) for k, v in pieces.items()}


def province_masks():
    data = json.loads((DATA / "china_provinces.geojson").read_text(encoding="utf-8-sig"))
    return {f["properties"]["gb"][3:5]: valid_area(shape(f["geometry"]))
            for f in data["features"] if f["geometry"]["type"] in ("Polygon", "MultiPolygon")}


def gap_dividers(areas, mask):
    # Split long gaps (estuaries, changed coastlines, cracks in the original)
    # before assigning them. Otherwise the whole gap can go to one district.
    tree = shp.STRtree(areas)
    for gap in polygons(mask.difference(shp.union_all(areas))):
        if gap.length < 0.01:
            continue
        if len(np.unique(tree.nearest(shp.points(shp.get_coordinates(gap))))) < 2:
            continue
        # Construct bisectors at full precision, snap only the final linework.
        boundary = shp.set_precision(gap.boundary, 0)
        seeds = shp.extract_unique_points(shp.segmentize(boundary, 0.002))
        owners = tree.nearest(shp.get_parts(seeds))
        cells = shp.get_parts(shp.voronoi_polygons(seeds, ordered=True))
        # Cross the edges by a few grid units so rounding cannot leave an open
        # end, which would merge distant parts of a long, thin gap.
        clip = gap.buffer(8 * GRID, quad_segs=1)
        for owner in np.unique(owners)[:-1]:
            edges = shp.coverage_union_all(cells[owners == owner]).boundary
            yield edges.intersection(clip)


def align(counties, masks):
    by_province = defaultdict(dict)
    for code, area in counties.items():
        by_province[province_of(code)][code] = area

    # The independent Taiwan layer replaces 710000 at runtime. Preserve that
    # code and its original islands for installations without taiwan.json.
    result = dict(by_province.pop("71"))
    masks = {k: masks[k] for k in sorted(by_province)}
    province_tree = shp.STRtree(list(masks.values()))
    boundaries = []
    for province, group in by_province.items():
        areas = list(group.values())
        # Do not extend an ordinary county tens or hundreds of kilometres to
        # cover an unlisted offshore island. The named island groups represent
        # whole archipelagos and do not have individual county boundaries.
        tree = shp.STRtree(areas)
        codes = list(group)
        islands = list(polygons(masks[province]))
        keep = []
        for island in islands:
            nearest = tree.nearest(island)
            if not codes[nearest].isdigit() or island.distance(areas[nearest]) <= 0.1:
                keep.append(island)
        masks[province] = shp.union_all(keep)
        boundaries.append(masks[province].boundary)
        boundaries.extend(shp.boundary(areas))
        boundaries.extend(gap_dividers(areas, masks[province]))

    # Node both sides together. A county junction on one side must also be
    # present on the other side for the exported TopoJSON to share that arc.
    edges = shp.union_all(boundaries, grid_size=GRID)
    faces = shp.get_parts(shp.polygonize(shp.get_parts(edges)))
    points = shp.point_on_surface(faces)
    owners = np.full(len(faces), -1)
    i, j = shp.STRtree(list(masks.values())).query(points, predicate="within")
    np.maximum.at(owners, i, j)

    for index, province in enumerate(masks):
        group = by_province[province]
        # Resolve overlaps in favour of smaller districts, including enclaves.
        codes = sorted(group, key=lambda k: (group[k].area, k))
        areas = [group[k] for k in codes]
        tree = shp.STRtree(areas)
        selected = np.flatnonzero(owners == index)
        samples = points[selected]
        matches = np.full(len(selected), len(codes))
        i, j = tree.query(samples, predicate="within")
        np.minimum.at(matches, i, j)
        # Only use a same-province neighbour for land absent in the source.
        missing = matches == len(codes)
        matches[missing] = tree.nearest(samples[missing])
        parts = defaultdict(list)
        for face, owner in zip(faces[selected], matches):
            parts[codes[owner]].append(face)

        for code in codes:
            # Keep real detached islands omitted by the coarser base map.
            # The two named archipelagos use province polygons instead of symbols.
            if code.isdigit():
                for island in polygons(group[code]):
                    if not len(province_tree.query(island, predicate="intersects")):
                        parts[code].append(island)
            result[code] = shp.coverage_union_all(parts[code])
            if result[code].is_empty or not result[code].is_valid:
                raise ValueError(f"Invalid or missing county {code}")
    return result


def encode(areas, properties):
    # Split closed rings only at junctions. All other points have the same
    # pair of neighbours on both sides of a shared edge.
    neighbours, junctions = {}, set()

    def vertices(ring):
        pts = [tuple(p) for p in np.rint(shp.get_coordinates(ring)[:-1] / GRID).astype(int).tolist()]
        for prev, p, nxt in zip(pts[-1:] + pts[:-1], pts, pts[1:] + pts[:1]):
            pair = (min(prev, nxt), max(prev, nxt))
            if neighbours.setdefault(p, pair) != pair:
                junctions.add(p)
        return pts

    rings = {code: [[vertices(r) for r in shp.get_rings(poly)] for poly in polygons(areas[code])]
             for code in properties}
    indices, arcs = {}, []

    def reference(pts):
        key = tuple(pts)
        if key not in indices:
            indices[key] = len(arcs)
            indices[key[::-1]] = ~len(arcs)
            # Remove redundant intersections along straight edges once per
            # shared arc. Endpoints stay fixed and tolerance is below one grid unit.
            line = shp.LineString(pts).simplify(0.9)
            coords = shp.get_coordinates(line).astype(int)
            arcs.append(np.diff(coords, axis=0, prepend=[[0, 0]]).tolist())
        return indices[key]

    def split(pts):
        cuts = [i for i, p in enumerate(pts) if p in junctions]
        if not cuts:
            cuts = [pts.index(min(pts))]
        cuts.append(cuts[0] + len(pts))
        cycle = pts + pts[:cuts[0] + 1]
        return [reference(cycle[a:b+1]) for a, b in zip(cuts, cuts[1:])]

    features = []
    for code, parts in rings.items():
        refs = [[split(ring) for ring in poly] for poly in parts]
        features.append({"type": "MultiPolygon" if len(parts) > 1 else "Polygon",
                         "properties": properties[code], "arcs": refs if len(parts) > 1 else refs[0]})
    collection = {"type": "GeometryCollection", "geometries": features}
    return {"type": "Topology", "transform": {"scale": [GRID, GRID], "translate": [0, 0]},
            "objects": {"xian_quanguo": collection}, "arcs": arcs}


def verify(topology, expected, masks):
    _, decoded = read_counties(topology)
    regions = list(decoded.values())
    if decoded.keys() != expected.keys() or not all(shp.is_valid(regions)):
        raise ValueError("County codes changed or exported rings are invalid")
    if not shp.coverage_is_valid(regions):
        raise ValueError("Overlaps or mismatched edges in exported TopoJSON")
    scores = {}
    for province, mask in masks.items():
        if province == "71":
            continue
        group = [g for k, g in decoded.items() if province_of(k) == province]
        outline = shp.coverage_union_all(group)
        scores[province] = mask.intersection(outline).area / mask.union(outline).area
        if scores[province] < 0.995:
            raise ValueError(f"Unexpected province coverage for {province}: {scores[province]:.6%}")
    print(f"Province IoU: mean {np.mean(list(scores.values())):.6%}, minimum {min(scores.values()):.6%}")


if __name__ == "__main__":
    source = json.loads((DATA / "xian_quanguo.json").read_text(encoding="utf-8-sig"))
    props, counties = read_counties(source, OFFSET)
    masks = province_masks()
    aligned = align(counties, masks)
    topo = encode(aligned, props)
    verify(topo, props, masks)
    OUTPUT.write_text(json.dumps(topo, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print(f"{OUTPUT.name}: {len(aligned)} regions, {len(topo['arcs'])} arcs")
