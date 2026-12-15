// A straight trend line through a series (least squares), from its first non-zero value: before a product has any
// data, its zeros would drag the line down. Points are evenly spaced (one per day, week or month), so x is the index.
export function fitTrend(values, { minPoints = 3 } = {}) {
  const start = values.findIndex((v) => v);
  if (start < 0 || values.length - start < minPoints) return null;
  const xs = [];
  const ys = [];
  for (let i = start; i < values.length; i++) {
    xs.push(i);
    ys.push(values[i] ?? 0);
  }
  const n = xs.length;
  const mx = xs.reduce((a, x) => a + x, 0) / n;
  const my = ys.reduce((a, y) => a + y, 0) / n;
  let sxy = 0;
  let sxx = 0;
  for (let i = 0; i < n; i++) {
    sxy += (xs[i] - mx) * (ys[i] - my);
    sxx += (xs[i] - mx) ** 2;
  }
  const slope = sxx ? sxy / sxx : 0;
  const intercept = my - slope * mx;
  return {
    start,
    // Change per point (per day, week or month)
    slope,
    at: (i) => (i < start ? undefined : intercept + slope * i),
  };
}
