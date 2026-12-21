"""Historical JMA event, station and map-region pairs for the strong-motion replay."""
import hashlib
import subprocess

import numpy as np

from fit import archive, degrees, ROOT, RAW

MAP = ROOT.parent / 'Data/jp_eqinfo_0.01_simplified.geojson'
PAIRS = RAW / 'pairs-eqinfo.npz'


def replay(mode):
    subprocess.run(['dotnet', 'run', '-c', 'Release', '--project',
                    'Calibration/Replay/QuakeO.Replay.csproj', '-p:NuGetAudit=false',
                    '--disable-build-servers', '--', mode], cwd=ROOT.parent, check=True)


def read_catalog():
    stations = {}
    positions = []
    for row in archive('code_p'):
        code, _, lat, lon, start, end = row.split(b'\t')[:6]
        stations.setdefault(code, []).append((start, end, len(positions)))
        positions.append((degrees(lat), degrees(lon)))

    events, readings = [], []
    for year in range(1997, 2025):
        headers = False
        active = False
        for line in archive(f'i{year}'):
            if not line[:1].isdigit():
                # The first header in a group is JMA's representative hypocentre.
                if headers:
                    continue
                headers = True
                active = False
                if (line[:1] not in (b'A', b'B', b'D') or
                        line[54:55] not in (b'J', b'D', b'd', b'V', b'v', b'W') or
                        not line[44:49].strip() or not line[52:54].isdigit()):
                    continue
                m = int(line[52:54]) / 10
                if m < 3:
                    continue
                try:
                    depth = int(line[44:49].replace(b' ', b'0')) / 100
                    lat = int(line[21:24]) + int(line[24:28].replace(b' ', b'0')) / 6000
                    lon = int(line[32:36]) + int(line[36:40].replace(b' ', b'0')) / 6000
                    date = line[1:13]
                    events.append((year, int(date), m, depth, lat, lon, line[:1] != b'A'))
                    active = True
                except ValueError:
                    continue
            else:
                headers = False
                if active and line[20:22].isdigit():
                    for start, end, site in stations.get(line[:7], []):
                        if start <= date and (not end or date < end):
                            readings.append((len(events)-1, site, int(line[20:22])))
                            break
    return np.array(events), np.array(positions), np.array(readings, dtype=np.int32)


def prepare():
    events, stations, readings = read_catalog()
    locations = np.vstack((stations, events[:, 4:6]))
    locations.astype('<f8').tofile(RAW / 'locations.bin')
    replay('distances')
    with open(RAW / 'distances.bin', 'rb') as stream:
        n = int.from_bytes(stream.read(4), 'little')
        distances = np.fromfile(stream, dtype='<f8').reshape(len(locations), n)
    (RAW / 'locations.bin').unlink()
    (RAW / 'distances.bin').unlink()
    # Rounded coordinates and simplified coastlines may leave coastal sites just offshore.
    site_d = distances[:len(stations)]
    nearest = site_d.argmin(axis=1)
    event, site, value = readings.T
    region = nearest[site]
    valid = site_d[site, region] <= 3
    maxima = np.zeros((len(events), n), dtype=np.int16)
    np.maximum.at(maxima, (event[valid], region[valid]), value[valid])
    ev, reg = np.nonzero(maxima)
    area = np.stack((ev, reg, distances[len(stations) + ev, reg], maxima[ev, reg]/10), axis=1)

    lat, lon = np.radians(events[event, 4:6].T)
    y, x = np.radians(stations[site].T)
    r = 12742 * np.arcsin(np.sqrt(np.sin((lat-y)/2)**2 +
                                  np.cos(lat)*np.cos(y)*np.sin((lon-x)/2)**2))
    point = np.stack((event, region, r, value/10), axis=1)
    np.savez_compressed(PAIRS, events=events, area=area, point=point,
                        map_hash=hashlib.sha256(MAP.read_bytes()).hexdigest())
    print('Events, station pairs, mapped stations (records), region pairs',
          len(events), len(point), valid.sum(), len(area))


if __name__ == '__main__':
    prepare()
