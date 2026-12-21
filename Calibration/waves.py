"""Run from repository root with ObsPy and the JMA tjma2001.zip archive.
https://www.data.jma.go.jp/eqev/data/bulletin/catalog/appendix/trtime/trt_j.html
"""
import zipfile
import numpy as np
from obspy.taup import TauPyModel
from obspy.taup.seismic_phase import SeismicPhase

with zipfile.ZipFile("Calibration/tjma2001.zip") as archive:
    rows = np.loadtxt(archive.open("tjma2001"), usecols=(4, 5, 1, 3))
depths, local = (np.unique(rows[:, i]) for i in range(2))
jma = rows[:, 2:].reshape(len(depths), len(local), 2)
depths = np.unique(np.r_[depths, 33, 35, 410, 660, 750, 800])
dist = np.r_[local, np.arange(2020, 20016, 20), np.pi * 6371.0088]
angles = dist / 6371.0088
model = TauPyModel(model="iasp91")


def curve(source, wave):
    # Take the earliest branch at each distance, including triplications.
    result = np.full(len(dist), np.inf)
    for name in [wave.lower(), wave, wave+"n", wave+"diff", wave*2]:
        phase = SeismicPhase(name, source)
        for a, b, t, u in zip(phase.dist, phase.dist[1:], phase.time, phase.time[1:]):
            if a == b:
                continue
            start = angles.searchsorted(min(a, b))
            end = angles.searchsorted(max(a, b), side="right")
            if end > start:
                current = result[start:end]
                np.minimum(current, t+(u-t)*(angles[start:end]-a)/(b-a), out=current)
    valid = np.isfinite(result)
    assert valid[0] and valid[-1], (source.source_depth, wave)
    return np.interp(dist, dist[valid], result[valid])


with open("Data/travel-times.bin", "wb") as f:
    def write(values):
        np.asarray(values, dtype="<f4").tofile(f)

    np.array([len(depths), len(dist), len(local)], dtype="<i4").tofile(f)
    write(depths)
    write(dist)
    for h in depths:
        source = model.model.depth_correct(h)
        for i, wave in enumerate("PS"):
            times = curve(source, wave)
            write(np.maximum.accumulate(times))
            if h <= 700:
                jp = np.array([np.interp(h, rows[::len(local), 0], column)
                               for column in jma[:, :, i].T])
                write(np.maximum.accumulate(jp))
