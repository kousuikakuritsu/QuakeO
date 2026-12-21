"""Fit strong-motion corrections and replay forecasts for Japan and China."""
import csv
from dataclasses import dataclass
import hashlib
import json
import sys

import numpy as np

from catalog import ROOT, RAW, MAP, PAIRS, prepare, replay
from fit import pgv

BINS = [.5, 1.5, 2.5, 3.5, 4.5, 5., 5.5, 6., 6.5]


def clip(x):
    return np.clip(x, 0, 1)


def radius(m):
    return np.sqrt(10**(-3.476 + .952*m) / np.pi)


def instrumental(m, h, distance):
    return 2.68 + 1.72 * (.58*m + .0038*np.minimum(h, 100) - 1.29 + np.log10(1.5)
                          - np.log10(distance + np.maximum(3, .0028*10**(.5*m)))
                          - .002*distance)


@dataclass
class Sample:
    event: np.ndarray
    region: np.ndarray
    m: np.ndarray
    h: np.ndarray
    r: np.ndarray
    obs: np.ndarray
    year: np.ndarray

    def __post_init__(self):
        self.train = ~np.isin(self.year, [2004, 2005, 2006, 2007, 2008, 2011, 2014, 2015, 2023, 2024])
        self.distance = np.hypot(self.h, np.maximum(0, self.r - .25*np.maximum(0, radius(self.m)-radius(8.2))))
        raw = instrumental(self.m, self.h, self.distance)
        scale = clip(np.minimum(self.m-2, (10-self.m)/2.5)) * clip((150-self.h)/50)
        self.old = raw + scale*np.interp(raw, [.5, 1.5, 2.5, 3.5, 4.5], [0, -.578219, -.697191, 0, .285373])
        self.deep = clip((self.h-100)/150) * clip(self.m-4.5)
        self.tail = self.deep * np.maximum(self.distance-200, 0)

    def features(self, mask):
        m, h, r = self.m[mask], self.h[mask], self.r[mask]
        raw = instrumental(m, h, np.sqrt(h*h + r*r + 8**2))
        x = raw + .285373*clip(raw-3.5)
        return np.stack([np.ones_like(x), x-4.5, np.clip(m-6, -1.5, 1.5),
                         np.clip((h-10)/50, 0, 1.6), np.exp(-r/30)], axis=1)


def read(kind):
    with np.load(PAIRS) as pairs:
        if 'map_hash' not in pairs or pairs['map_hash'] != hashlib.sha256(MAP.read_bytes()).hexdigest():
            raise ValueError('Region map differs from cached geometry. Run with --refresh.')
        event, region, r, obs = pairs[kind].T
        event = event.astype(int)
        year, _, m, h = pairs['events'][event, :4].T
    return Sample(event, region.astype(int), m, h, r, obs, year)


def fit_threshold(area, point):
    # Joint regional/station objective, regularized logistic regression by Newton steps.
    xs, ys, ws = [], [], []
    for s, weight in [(area, 1.), (point, .35)]:
        mask = s.train & (s.h < 135) & (s.m <= 7.5) & (s.old >= 2.7)
        xs.append(s.features(mask))
        ys.append(s.obs[mask] >= 4.5)
        ws.append(np.full(mask.sum(), weight))
    x, y, w = np.vstack(xs), np.hstack(ys), np.hstack(ws)
    beta = np.zeros(x.shape[1])
    for _ in range(16):
        p = 1/(1+np.exp(-x @ beta))
        curvature = x.T @ (x * (w*p*(1-p))[:, None]) + 2*np.eye(len(beta))
        beta += np.linalg.solve(curvature, x.T @ (w*(y-p)) - 2*beta)
    # A log-odds margin of 0.55 favours recall. Normalize to intensity units.
    beta[0] += .55
    return np.round(beta/beta[1], 6)


def region_offsets(area, mask, residual, n):
    # Remove the common error for each earthquake, shrink sparse regions to zero.
    ev, reg = area.event[mask], area.region[mask]
    centered = residual[mask] - np.bincount(ev, residual[mask])[ev]/np.bincount(ev)[ev]
    effect = np.bincount(reg, centered, minlength=n)/(np.bincount(reg, minlength=n)+15)
    return np.round(np.clip(effect, -.35, .35), 3)


def forecast(s, beta, slope, offsets):
    m, h, old = s.m, s.h, s.old
    site, deep_site = offsets[s.region].T
    mask = (old > 2) & (h < 160) & (m > 3)
    fitted = np.zeros_like(old)
    fitted[mask] = 4.5 + s.features(mask) @ beta - old[mask]
    large = clip((m-7.2)/.4)
    strong = fitted + large*np.maximum(0, .285373*clip((m-7.5)/2.5)-fitted) + site
    delta = np.clip((old-2)*.7, 0, 1.1)
    gain = clip((160-h)/40) * clip(m-3)
    return old + gain*np.clip(strong, -delta, delta) + slope*s.tail + s.deep*deep_site


def train(area, point, n):
    beta = fit_threshold(area, point)
    t = area.train & (area.h >= 200) & (area.m >= 5.5)
    tail = area.tail[t]
    slope = round(tail @ (area.obs-area.old)[t] / (tail @ tail), 9)
    residual = area.obs - forecast(area, beta, slope, np.zeros((n, 2)))
    t = area.train & (area.h <= 135) & (area.m <= 7.5) & (area.old >= 2.5)
    u = area.train & (area.h >= 150) & (area.m >= 5.5)
    offsets = np.stack([region_offsets(area, t, residual, n),
                        region_offsets(area, u, residual, n)], axis=1)
    return beta, slope, offsets


def source_nodes(locations):
    # Half-degree grid, longitude 120..160 and latitude 20..50. Outside the
    # supported area all four nodes have zero weight. Keep the outer rim zero.
    lat, lon = locations.T
    x, y = (lon-120)*2, (lat-20)*2
    ix, iy = np.floor(x).astype(int), np.floor(y).astype(int)
    for dx in (0, 1):
        for dy in (0, 1):
            a, b = ix+dx, iy+dy
            valid = (a > 0) & (a < 80) & (b > 0) & (b < 60)
            yield np.where(valid, b*81+a, 0), valid*(1-abs(a-x))*(1-abs(b-y))


def source_grid(area, mask, residual, locations):
    # Bound the contribution of a widely recorded earthquake to one event.
    ids = area.event[mask]
    weights = 1/(3+np.bincount(ids)[ids])
    count, total = np.zeros(81*61), np.zeros(81*61)
    for node, weight in source_nodes(locations[ids]):
        count += np.bincount(node, weights*weight, minlength=len(count))
        total += np.bincount(node, weights*weight*residual[mask], minlength=len(count))
    return np.round(np.clip(total/(count+5), -.4, .4), 3)


def source_effect(grid, locations):
    return sum(grid[node]*weight for node, weight in source_nodes(locations))


def regional_features(s, mask):
    m, h, r = s.m[mask], s.h[mask], s.r[mask]
    x = instrumental(m, h, np.sqrt(h*h + r*r + 64))
    # Reduce the very shallow penalty for larger ruptures.
    shallow = clip((12-h)/10)*(1-.6*clip(m-5.5))
    features = np.stack([np.ones_like(x), clip(x-1), clip(x-2), clip(x-3), clip(x-4),
                         shallow, clip((h-20)/40), clip((h-75)/50), np.exp(-r/30),
                         np.exp(-r/3), np.clip(m-5, -2, 2), clip(m-6), clip((r-200)/400)], axis=1)
    return x, features


def strong_features(x, features, offsets, effect):
    return np.column_stack((features[:, 0], x-4.5, features[:, 5:], offsets[:, 0], offsets[:, 2], effect))


def fit_regional(area, point, previous_offsets, locations):
    x, features = regional_features(area, slice(None))
    # Suppress the effect of censoring at shindo 1 and limit individual outliers.
    mask = area.train & (area.h <= 120) & (area.m <= 7.5) & (x >= 1.3)
    a, y = features[mask], (area.obs-x)[mask]
    weights = np.ones(len(y))
    for _ in range(6):
        beta = np.linalg.solve(a.T @ (a*weights[:, None]) + 20*np.eye(a.shape[1]), a.T @ (weights*y))
        weights = 1/np.maximum(1, abs(y-a@beta)/.6)
    residual = area.obs-x-features@beta
    site = region_offsets(area, mask, residual, len(previous_offsets))
    grid = source_grid(area, mask, residual-site[area.region], locations)
    effect = source_effect(grid, locations)
    offsets = np.column_stack((previous_offsets, site))

    # Fit the 5-lower boundary jointly, with less weight on individual stations.
    design, labels, weights = [], [], []
    for s, weight in [(area, 1.), (point, .1)]:
        mask = s.train & (s.h <= 130) & (s.m <= 7.5)
        mask &= (x >= 2.5) if s is area else (s.old >= 2.4)
        design.append(strong_features(*regional_features(s, mask), offsets[s.region[mask]], effect[s.event[mask]]))
        labels.append(s.obs[mask] >= 4.5)
        weights.append(np.full(mask.sum(), weight))
    a, y, w = np.vstack(design), np.hstack(labels), np.hstack(weights)
    b = np.zeros(a.shape[1])
    for _ in range(14):
        p = 1/(1+np.exp(-a@b))
        curvature = a.T @ (a*(w*p*(1-p))[:, None]) + 3*np.eye(len(b))
        b += np.linalg.solve(curvature, a.T @ (w*(y-p))-3*b)
    return np.round(beta, 6), np.round(b/b[1], 6), offsets, grid


@dataclass
class RegionalFit:
    slope: float
    beta: np.ndarray
    threshold: np.ndarray
    offsets: np.ndarray
    grid: np.ndarray
    prior: np.ndarray


def regional_forecast(s, model, locations):
    site = model.offsets[s.region]
    value = s.old.copy()
    active = (value > .5) & (s.h < 160)
    x, features = regional_features(s, active)
    effect = source_effect(model.grid, locations[s.event[active]])
    m, h, base = s.m[active], s.h[active], value[active]
    typical = x + features@model.beta + site[active, 2] + effect
    strong = 4.5 + strong_features(x, features, site[active], effect)@model.threshold
    strong += .21-.04*clip(m-6)
    fitted = np.minimum(strong, typical + .55*np.maximum(0, typical-2.8))
    # Few deep 5-lower events constrain this refit. Blend towards the previous
    # station-heavy classifier where it gives a stronger near-field estimate.
    prior = model.prior
    previous = (x + .285373*clip(x-3.5) + prior[0] + prior[2]*np.clip(m-6, -1.5, 1.5)
                + prior[3]*np.clip((h-10)/50, 0, 1.6) + prior[4]*features[:, 8] + site[active, 0])
    weight = np.maximum(clip((h-75)/50)*clip((previous-3)/1.5), clip(fitted-4.5))
    fitted += weight*np.maximum(0, previous-fitted)
    floor = base + site[active, 0] + .285373*clip((m-7.5)/2.5)
    fitted += clip((m-7.2)/.4)*np.maximum(0, floor-fitted)
    limit = np.minimum(1.1, (base-.5)*.85)
    value[active] += clip((160-h)/40)*np.clip(fitted-base, -limit, limit)
    return value + model.slope*s.tail + s.deep*site[:, 1]


def generate_grid(grid):
    rows = ['// Generated by Calibration/strong.py --write-offsets. Units: 0.001 shindo.',
            'namespace QuakeO.Maps;', '', 'internal static partial class IntensityCalibration', '{',
            '    private static ReadOnlySpan<short> SourceNodes =>', '    [']
    for row in np.rint(grid*1000).astype(int).reshape(61, 81):
        rows.append('        ' + ', '.join(map(str, row)) + ',')
    return '\n'.join(rows + ['    ];', '}', ''])


def metrics(pred, obs):
    strong, alarm = obs >= 4.5, pred >= 4.5
    tp, fp, fn = (strong & alarm).sum(), (~strong & alarm).sum(), (strong & ~alarm).sum()
    errors = abs(pred-obs)
    return (f'{tp:4} {fp:4} {fn:4}  {2*tp/max(1,2*tp+fp+fn):.3f}  '
            f'{errors[strong].mean() if strong.any() else np.nan:.3f} {errors.mean():.3f}')


def check_regional_scores(observed, before, after):
    # Guard the displayed area maxima on the fixed historical replay, not just
    # the classification implementation. Unreported areas are not scored.
    assert np.isfinite(after).all()
    actual, old, new = (np.digitize(values, BINS) for values in (observed, before, after))
    assert (actual == new).mean() >= (actual == old).mean()
    assert abs(actual-new).mean() <= abs(actual-old).mean()
    assert ((actual >= 5) & (new < 5)).sum() <= ((actual >= 5) & (old < 5)).sum()
    assert ((actual < 5) & (new >= 5)).sum() <= ((actual < 5) & (old >= 5)).sum()


def report(s, pred, before, check_regions=False):
    recent = np.isin(s.year, [2014, 2015, 2023, 2024])
    historical = (s.year >= 2004) & (s.year <= 2008)
    other = ~s.train
    print('pairs, TP FP FN F1 strong-MAE MAE (before | after)')
    for label, mask in [('train', s.train), ('dev', recent), ('2004-08', historical),
                        ('2011', s.year == 2011), ('non-fit', other),
                        ('M>=7', other & (s.m>=7)), ('M9', s.m>=9),
                        ('H>=100', other & (s.h>=100)), ('H>=200', other & (s.h>=200))]:
        print(f'{label:10} {mask.sum():7}', metrics(before[mask], s.obs[mask]), '|',
              metrics(pred[mask], s.obs[mask]))
    observed = np.digitize(s.obs[other], BINS)
    for prediction in [before, pred]:
        bands = np.digitize(prediction[other], BINS)
        print('Exact band, band MAE', (bands == observed).mean(), abs(bands-observed).mean())
    _, indices = np.unique(s.event[other], return_inverse=True)
    peaks = np.zeros((3, indices.max()+1))
    for row, values in zip(peaks, [s.obs, before, pred]):
        np.maximum.at(row, indices, values[other])
    print('Event peaks', peaks.shape[1], metrics(peaks[1], peaks[0]), '|', metrics(peaks[2], peaks[0]))
    if check_regions:
        check_regional_scores(s.obs[other], before[other], pred[other])
        check_regional_scores(*peaks)


def china_contour():
    with (ROOT/'china.csv').open(encoding='utf8') as stream:
        rows = list(csv.DictReader(stream))
    original = len(rows)
    with (ROOT/'china-contour-check.csv').open(encoding='utf8') as stream:
        rows.extend(csv.DictReader(stream))
    year, m, h, area = (np.array([float(row[k]) for row in rows])
                        for k in ['year', 'magnitude', 'depth_km', 'vi_km2'])
    r = np.sqrt(area/np.pi)
    train = (year <= 2022) & (year != 2018) & (np.arange(len(rows)) < original)
    x = np.stack([np.ones_like(h), (h-10)/10], axis=1)*clip((m-6.5)/.5)[:, None]
    y = 3*pgv(m, h, r)+3.27-5.5

    def fit(mask):
        return np.linalg.solve(x[mask].T@x[mask] + 2*np.eye(2), x[mask].T@y[mask])

    def errors(coeff):
        lo, hi = np.zeros_like(r), np.full_like(r, 500.)
        for _ in range(36):
            mid = (lo+hi)/2
            above = china_baseline(m, h, mid, coeff) >= 5.5
            lo, hi = np.where(above, mid, lo), np.where(above, hi, mid)
        return abs(lo-r)

    coeff = np.round(fit(train), 6)
    old, new = errors((0, 0)), errors(coeff)
    loo = np.array([errors(fit(np.arange(len(r)) != i))[i] for i in range(len(r))])
    print('China VI radius (km)', coeff, 'held-out MAE', old[~train].mean(), new[~train].mean(),
          'all before/LOO', old.mean(), loo.mean())
    print('China held-out errors (km), improved/unchanged/worse:',
          (new[~train] < old[~train]).sum(), (new[~train] == old[~train]).sum(), (new[~train] > old[~train]).sum())
    assert new[~train].mean() < old[~train].mean() and loo.mean() < old.mean()
    return coeff


def china_baseline(m, h, r, contour=(0, 0)):
    # Survey samples are below M8.2 and shallower than 100 km.
    base = 3*pgv(m, h, r) + 3.27
    shift = (contour[0] + contour[1]*np.clip((h-10)/10, -.5, 1.2))
    shift *= clip((40-h)/18)
    shift = shift*clip((m-6.5)/.5)*clip(8.1-m)
    base -= shift*clip(r/15)*clip(base-4.5)*clip(7-base)
    span = np.maximum(1., 3*pgv(m, h, 0) + 3.27 - 5.5)
    weight = clip(m-4.5)*np.exp(-.55*np.maximum(0, m-7))*clip((40-h)/20)
    return base + weight*.777454*np.minimum(h/10, 1.5)*np.maximum(0, base-5.5)/span


def china_feature(m, h, baseline):
    return np.clip(m-7.1, 0, .9) * clip((40-h)/20) * clip(baseline-8.5)


def china():
    with (ROOT/'china-strong.csv').open(encoding='utf8') as stream:
        rows = list(csv.DictReader(stream))
    m, h, obs = (np.array([float(row[key]) for row in rows])
                 for key in ['magnitude', 'depth_km', 'peak'])
    old = china_baseline(m, h, 0)
    x, y = china_feature(m, h, old), obs-old
    # One-parameter ridge fit. Subtract each event's contribution before scoring it.
    num, den = x @ y, x @ x + .5
    slope = round(num/den, 6)
    held = old + x*(num-x*y)/(den-x*x)
    print('China slope, peak MAE before and leave-one-out',
          slope, abs(y).mean(), abs(held-obs).mean())
    return slope


def check_china(stream, slope, contour):
    # Region index -1 selects the China scale in the C# replay.
    m, h, r = np.meshgrid(np.arange(4.5, 8.21, .05), [0, 5, 10, 11, 12, 13, 14, 15, 17, 20, 22, 25, 35, 40],
                          np.arange(0, 500, 2), indexing='ij')
    old = china_baseline(m, h, r)
    base = china_baseline(m, h, r, contour)
    pred = base + slope*china_feature(m, h, base)
    assert np.allclose(base[:, :, 0], old[:, :, 0])
    assert np.all((pred >= 8.5) == (old >= 8.5))
    bands = np.floor(pred + .5)
    bands = np.where(bands < 2, 0, np.minimum(12, bands))
    assert np.all(np.diff(bands, axis=0) >= 0)
    assert np.all(np.diff(bands, axis=2) <= 0)
    np.stack([m, h, r, -np.ones_like(m), bands, np.zeros_like(m), np.zeros_like(m)], axis=-1).astype('<f8').tofile(stream)


def generate_offsets(codes, offsets):
    lines = [
        '// Generated by Calibration/strong.py --write-offsets from JMA observations.',
        'namespace QuakeO.Maps;',
        '',
        'internal readonly record struct JapanRegionOffsets(double Strong, double Deep, double Typical)',
        '{',
        '    public static JapanRegionOffsets ForCode(string code) => code switch',
        '    {',
    ]
    for code, (strong, deep, typical) in sorted(zip(codes, offsets)):
        lines.append(f'        "{code}" => new({strong:.3f}, {deep:.3f}, {typical:.3f}),')
    lines += ['        _ => default', '    };', '}']
    return '\n'.join(lines) + '\n'


def check_cases(stream, sample, prediction, locations):
    # Little-endian doubles for the headless .NET replay.
    np.stack([sample.m, sample.h, sample.r, sample.region,
              np.digitize(prediction, BINS), *locations[sample.event].T], axis=1).astype('<f8').tofile(stream)


def check_grid(stream, model):
    # A higher magnitude or nearer distance must not reduce the forecast band.
    grid = np.meshgrid(np.arange(1, 10.01, .05),
                       [0, 3, 6, 10, 20, 35, 50, 80, 105, 120, 140, 200, 500, 680],
                       np.r_[np.arange(0, 30), np.arange(30, 201, 5), np.arange(210, 1500, 30)],
                       indexing='ij')
    m, h, r = [x.ravel() for x in grid]
    zeros = np.zeros(len(m), dtype=int)
    extremes = np.unique([model.offsets.argmin(axis=0), model.offsets.argmax(axis=0)])
    cases = [(code, 0., 0.) for code in extremes]
    for node in (model.grid.argmin(), model.grid.argmax()):
        row, col = divmod(node, 81)
        cases.append((0, 20+row/2, 120+col/2))
    for code, lat, lon in cases:
        sample = Sample(zeros, zeros + code, m, h, r, zeros, zeros)
        locations = np.array([[lat, lon]])
        predicted = regional_forecast(sample, model, locations)
        bands = np.digitize(predicted.reshape(grid[0].shape), BINS)
        assert np.all(np.diff(bands, axis=0) >= 0)
        assert np.all(np.diff(bands, axis=2) <= 0)
        check_cases(stream, sample, predicted, locations)


if __name__ == '__main__':
    china_slope, contour = china(), china_contour()
    if '--refresh' in sys.argv or not PAIRS.exists():
        prepare()
    area, point = read('area'), read('point')
    with MAP.open(encoding='utf8') as stream:
        codes = [f['properties']['code'] for f in json.load(stream)['features'] if f['properties']['code']]
    previous = train(area, point, len(codes))
    with np.load(PAIRS) as pairs:
        locations = pairs['events'][:, 4:6]
    model = RegionalFit(previous[1], *fit_regional(area, point, previous[2], locations), previous[0])
    print('Deep slope, typical, threshold and prior models:', model.slope, model.beta, model.threshold, model.prior)
    for name, generated in [('JapanRegionOffsets.g.cs', generate_offsets(codes, model.offsets)),
                             ('JapanSourceGrid.g.cs', generate_grid(model.grid))]:
        path = ROOT.parent/'Maps'/name
        if '--write-offsets' in sys.argv:
            path.write_text(generated, encoding='utf8')
        if not path.exists() or path.read_text(encoding='utf8') != generated:
            raise ValueError('Region coefficients changed. Review the fit before regenerating.')
    cases = RAW/'cases.bin'
    for label, s in [('Regions', area), ('Stations', point)]:
        pred = regional_forecast(s, model, locations)
        print(label)
        before = forecast(s, *previous)
        report(s, pred, before, check_regions=s is area and '--check' in sys.argv)
        if '--check' in sys.argv:
            with cases.open('wb' if s is area else 'ab') as stream:
                check_cases(stream, s, pred, locations)
    if '--check' in sys.argv:
        with cases.open('ab') as stream:
            check_grid(stream, model)
            check_china(stream, china_slope, contour)
        replay('check')
        cases.unlink()
