"""Run with Python 3 and NumPy. JMA archives are cached beside this file."""
from pathlib import Path
from zipfile import ZipFile
from urllib.request import urlopen
import csv
import numpy as np

ROOT = Path(__file__).resolve().parent
RAW = ROOT / 'raw'
BASE = 'https://www.data.jma.go.jp/eqev/data/bulletin/data/shindo/'


def archive(name):
    RAW.mkdir(exist_ok=True)
    path = RAW / (name + '.zip')
    if not path.exists():
        with urlopen(BASE + path.name, timeout=90) as stream:
            path.write_bytes(stream.read())
    with ZipFile(path) as z:
        return z.read(name + '.dat').splitlines()


def degrees(dm):
    return int(dm[:-2]) + int(dm[-2:]) / 60


def japan():
    stations = {}
    for row in archive('code_p'):
        code, _, lat, lon, start, end = row.split(b'\t')[:6]
        stations.setdefault(code, []).append((start, end, degrees(lat), degrees(lon)))
    rows = []
    event = 0
    for year in range(2014, 2025):
        active = False
        for line in archive('i' + str(year)):
            if not line[:1].isdigit():
                event += 1
                active = False
                if line[:1] != b'A' or line[54:55] not in (b'J', b'D', b'd', b'V', b'v'):
                    continue
                try:
                    m = int(line[52:54]) / 10
                    h = int(line[44:49].replace(b' ', b'0')) / 100
                    lat = int(line[21:24]) + int(line[24:28]) / 6000
                    lon = int(line[32:36]) + int(line[36:40]) / 6000
                except ValueError:
                    continue
                date = line[1:13]
                active = 3 <= m <= 7.5 and 0 <= h <= 100 and bool(line[44:49].strip())
            elif active and line[20:22].isdigit():
                for start, end, y, x in stations.get(line[:7], []):
                    if start <= date and (not end or date < end):
                        rows.append((year, event, m, h, lat, lon, y, x, int(line[20:22])/10))
                        break
    year, event, m, h, lat, lon, y, x, obs = np.array(rows).T
    lat, lon, y, x = np.radians([lat, lon, y, x])
    r = 12742 * np.arcsin(np.sqrt(np.sin((lat-y)/2)**2 +
                                  np.cos(lat)*np.cos(y)*np.sin((lon-x)/2)**2))
    d = np.hypot(h, r)
    base = 2.68 + 1.72 * pgv(m, h, r)
    train = (year >= 2016) & (year <= 2022) & (base >= 1.5) & (d <= 300)
    # Linear interpolation of residuals against the original instrumental estimate.
    # Omitting the 3.5 knot forces zero correction at that boundary.
    knots = np.array([1.5, 2.5, 4.5])
    features = np.maximum(0, 1 - np.abs(np.minimum(base[:, None], 4.5) - knots))
    weight = np.sqrt(np.where(obs[train] >= 4.5, 5., 1.))
    coef = np.linalg.lstsq(features[train] * weight[:, None],
                           (obs - base)[train] * weight, rcond=None)[0]
    print('JP fit', train.sum(), len(np.unique(event[train])), coef)

    correction = features @ np.round(coef, 6)
    bins = [.5,1.5,2.5,3.5,4.5,5.,5.5,6.,6.5]
    for period in (year > 2022, year < 2016):
        print("JP evaluation", np.unique(year[period]))
        for label, mask in [('all', obs>=0), ('strong', obs>=4.5), ('fit domain', (base>=1.5)&(d<=300))]:
            test = period & mask
            print(label, test.sum(), len(np.unique(event[test])))
            for v in [base, base+correction]:
                actual, predicted = np.digitize(obs[test],bins), np.digitize(v[test],bins)
                print('MAE, hit, under, predicted strong', np.abs(v[test]-obs[test]).mean(),
                      (actual==predicted).mean(),(actual>predicted).mean(),(predicted>=5).sum())


def pgv(m, h, r):
    d = np.hypot(h, r)
    return (.58*m + .0038*h - 1.29 + np.log10(1.5)
            - np.log10(d + np.maximum(3, .0028*10**(.5*m))) - .002*d)


def china():
    with (ROOT/'china.csv').open(encoding='utf8') as f:
        rows = list(csv.DictReader(f))
    keys = ['year', 'magnitude', 'depth_km', 'peak', 'vi_km2']
    year, m, h, peak, area = (np.array([float(row[k]) for row in rows]) for k in keys)
    r = np.sqrt(area / np.pi)
    train = (year <= 2022) & (year != 2018)
    depth = np.minimum(h / 10, 1.5)
    # The default bias is -0.5 and PGV is in cm/s, so 9.77 - 6 - 0.5 = 3.27.
    baseline = 3 * pgv(m, h, 0) + 3.27
    err = peak - baseline
    near = round(depth[train] @ err[train] / (depth[train] @ depth[train]), 6)
    print('CN fit', train.sum(), near)
    weight = (np.clip(m - 4.5, 0, 1) * np.exp(-.55 * np.maximum(0, m - 7))
              * np.clip((40 - h) / 20, 0, 1))
    for enabled in [0, 1]:
        def estimate(distance):
            base = 3 * pgv(m, h, distance) + 3.27
            span = np.maximum(1., baseline - 5.5)
            return base + enabled * weight * near * depth * np.maximum(0, base - 5.5) / span

        lo, hi = np.zeros_like(r), np.full_like(r, 2000.)
        for _ in range(40):
            mid = (lo + hi) / 2
            above = estimate(mid) >= 5.5
            lo, hi = np.where(above, mid, lo), np.where(above, hi, mid)
        for test in [~train, np.isin(year, [2018, 2024])]:
            print('CN events, peak/radius MAE', test.sum(),
                  abs(estimate(0) - peak)[test].mean(), abs(lo - r)[test].mean())
        print('peak, obs, radius, obs', np.round(np.stack([estimate(0), peak, lo, r], 1)[~train], 3))


if __name__ == '__main__':
    china()
    japan()
