#!/usr/bin/env python3
# -------------------------------------------------------------------------------------------------
# Copyright (c) Microsoft Corporation. All rights reserved.
# Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
# -------------------------------------------------------------------------------------------------
"""Captures server-side metrics for each measured step of a shard-sweep run (read-only).

Reads the step windows (measureStartedUtc/measureEndedUtc) from <run-dir>/<label>-xsNN.json, then queries:
  - Azure Monitor metrics at 1-minute grain for each SQL database (every shard, and the baseline database) and
    each Container App;
  - App Insights (requests, SQL dependencies per request, exceptions) for each target that names a component.

Only 1-minute points that lie wholly inside a step's measured window are used, so warm-up and cooldown are excluded.

  python3 capture-metrics.py <run-dir> --resources server-resources.json [--out <dir>]

server-resources.json maps each sweep label to its Azure resource ids:
  {
    "sharded":  { "sql": ["/subscriptions/.../databases/shard00", "..."], "containerApp": "/subscriptions/.../containerApps/fhir-sharded",
                  "appInsights": "/subscriptions/.../components/ai-sharded" },
    "baseline": { "sql": ["/subscriptions/.../databases/fhir"], "containerApp": "...", "appInsights": "..." }
  }

Writes to <out> (default <run-dir>/server-metrics):
  sql-metrics.csv          label, fraction, concurrency, database, metric, avg, max, points
  sql-summary.csv          per step and metric across a target's databases: mean, hottest database, and skew (max/mean)
  app-metrics.csv          the same per Container App
  ai-requests.csv          server-side duration percentiles and failures by operation and result code
  ai-sql-fanout.csv        SQL dependency calls and time per request, by operation (the fan-out factor)
  ai-sql-targets.csv       SQL dependency calls and duration by target (per shard database)
  ai-exceptions.csv        top exceptions
Needs the Azure CLI, signed in with read access (Monitoring Reader on the databases and apps, Reader on App Insights).
"""

import argparse
import csv
import datetime as dt
import glob
import json
import os
import re
import shlex
import subprocess
import sys

SQL_METRICS = ["cpu_percent", "log_write_percent", "physical_data_read_percent", "workers_percent", "sessions_count",
               "sql_instance_cpu_percent", "deadlock", "connection_failed"]
APP_METRICS = ["UsageNanoCores", "WorkingSetBytes", "Replicas", "Requests", "RestartCount"]
GRAIN = dt.timedelta(minutes=1)

AI_QUERIES = {
    "ai-requests": """
requests
| where timestamp between (datetime({start}) .. datetime({end})){role}
| summarize count=sum(itemCount), failed=sumif(itemCount, success == false),
    p50=percentile(duration, 50), p95=percentile(duration, 95), p99=percentile(duration, 99), max=max(duration)
    by name, resultCode
| order by ['count'] desc""",
    "ai-sql-fanout": """
let r = requests | where timestamp between (datetime({start}) .. datetime({end})){role} | project operation_Id, name;
dependencies
| where timestamp between (datetime({start}) .. datetime({end})) and type == "SQL"{role}
| summarize sqlCalls=count(), sqlMs=sum(duration) by operation_Id
| join kind=rightouter r on operation_Id
| extend sqlCalls=coalesce(sqlCalls, 0), sqlMs=coalesce(sqlMs, 0.0)
| summarize requests=count(), avgSqlCalls=avg(sqlCalls), p95SqlCalls=percentile(sqlCalls, 95), avgSqlMs=avg(sqlMs),
    p95SqlMs=percentile(sqlMs, 95) by name
| order by requests desc""",
    "ai-sql-targets": """
dependencies
| where timestamp between (datetime({start}) .. datetime({end})) and type == "SQL"{role}
| summarize calls=sum(itemCount), failed=sumif(itemCount, success == false), avgMs=avg(duration),
    p95Ms=percentile(duration, 95), p99Ms=percentile(duration, 99) by target
| order by target asc""",
    "ai-exceptions": """
exceptions
| where timestamp between (datetime({start}) .. datetime({end})){role}
| summarize count=sum(itemCount) by type, message=substring(outerMessage, 0, 160)
| top 25 by ['count'] desc""",
}


def parse_time(value):
    """Parses .NET round-trip and Azure Monitor timestamps (up to 7 fractional digits, Z or an offset)."""
    m = re.match(r"^(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2})(?:\.(\d+))?(Z|[+-]\d{2}:\d{2})?$", value)
    if not m:
        raise ValueError(f"Unrecognized timestamp '{value}'.")
    base = dt.datetime.strptime(m.group(1), "%Y-%m-%dT%H:%M:%S")
    micros = int((m.group(2) or "0")[:6].ljust(6, "0"))
    zone = m.group(3) or "Z"
    offset = dt.timedelta(0) if zone == "Z" else (1 if zone[0] == "+" else -1) * dt.timedelta(hours=int(zone[1:3]), minutes=int(zone[4:6]))
    return (base + dt.timedelta(microseconds=micros) - offset).replace(tzinfo=dt.timezone.utc)


def iso(t):
    return t.astimezone(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")


def load_steps(run_dir):
    """Returns [(label, fraction, concurrency, start, end)] from the sweep JSON files in run_dir."""
    steps = []
    for path in sorted(glob.glob(os.path.join(run_dir, "*-xs[0-9][0-9]*.json"))):
        with open(path, encoding="utf-8-sig") as f:
            sweep = json.load(f)
        for step in sweep.get("steps", []):
            start, end = step.get("measureStartedUtc"), step.get("measureEndedUtc")
            if not start or not end or start.startswith("0001"):
                raise SystemExit(f"{path}: step c={step.get('concurrency')} has no measured window; rerun with a harness that records it.")
            steps.append((sweep["label"], sweep["crossShardFraction"], step["concurrency"], parse_time(start), parse_time(end)))
    if not steps:
        raise SystemExit(f"No <label>-xsNN.json sweep results in {run_dir}.")
    return steps


def points_in(points, start, end):
    """Points (timestamp, average, maximum) whose whole 1-minute grain lies inside [start, end]."""
    return [p for p in points if p[0] >= start and p[0] + GRAIN <= end]


def aggregate(points):
    avgs = [p[1] for p in points if p[1] is not None]
    maxes = [p[2] for p in points if p[2] is not None]
    return (sum(avgs) / len(avgs) if avgs else None, max(maxes) if maxes else None, len(points))


def summarize(rows):
    """Per (label, fraction, concurrency, metric): mean of the databases' averages, the hottest database, and max/mean skew."""
    groups = {}
    for label, fraction, concurrency, resource, metric, avg, mx, _ in rows:
        if avg is not None:
            groups.setdefault((label, fraction, concurrency, metric), []).append((avg, mx, resource))
    out = []
    for key, values in sorted(groups.items()):
        mean = sum(v[0] for v in values) / len(values)
        hottest = max(values, key=lambda v: v[0])
        peak = max((v[1] for v in values if v[1] is not None), default=None)
        out.append(key + (len(values), mean, hottest[0], hottest[2], peak, hottest[0] / mean if mean else None))
    return out


class Az:
    def __init__(self, command):
        self.command = shlex.split(command)

    def run(self, args):
        proc = subprocess.run(self.command + args + ["-o", "json"], capture_output=True, text=True)
        if proc.returncode != 0:
            raise RuntimeError(proc.stderr.strip().splitlines()[-1] if proc.stderr.strip() else f"exit {proc.returncode}")
        return json.loads(proc.stdout) if proc.stdout.strip() else None

    def metric(self, resource, metric, start, end):
        data = self.run(["monitor", "metrics", "list", "--resource", resource, "--metrics", metric, "--interval", "PT1M",
                         "--aggregation", "Average", "Maximum", "--start-time", iso(start), "--end-time", iso(end)])
        points = []
        for value in (data or {}).get("value", []):
            for series in value.get("timeseries", []):
                for d in series.get("data", []):
                    points.append((parse_time(d["timeStamp"]), d.get("average"), d.get("maximum")))
        return points

    def kql(self, app, query, start, end):
        data = self.run(["monitor", "app-insights", "query", "--ids", app, "--analytics-query", query,
                         "--start-time", iso(start), "--end-time", iso(end)])
        tables = (data or {}).get("tables") or []
        if not tables:
            return [], []
        return [c["name"] for c in tables[0]["columns"]], tables[0]["rows"]


def short(resource):
    return resource.rstrip("/").split("/")[-1]


def write_csv(path, header, rows):
    with open(path, "w", newline="", encoding="utf-8") as f:
        w = csv.writer(f)
        w.writerow(header)
        for row in rows:
            w.writerow(["" if v is None else (round(v, 3) if isinstance(v, float) else v) for v in row])


def capture_metrics(az, steps, resources, kind, metrics, warn):
    """Queries each resource once over the whole run per metric, then splits the points into step windows."""
    rows = []
    for label in sorted({s[0] for s in steps}):
        ids = resources.get(label, {}).get(kind) or []
        ids = [ids] if isinstance(ids, str) else ids
        label_steps = [s for s in steps if s[0] == label]
        start = min(s[3] for s in label_steps) - GRAIN
        end = max(s[4] for s in label_steps) + GRAIN
        for resource in ids:
            for metric in metrics:
                try:
                    points = az.metric(resource, metric, start, end)
                except RuntimeError as e:
                    warn(f"{label} {short(resource)} {metric}: {e}")
                    continue
                for _, fraction, concurrency, s_start, s_end in label_steps:
                    avg, mx, n = aggregate(points_in(points, s_start, s_end))
                    rows.append((label, fraction, concurrency, short(resource), metric, avg, mx, n))
    return rows


def role_filter(target):
    """KQL that selects one target's telemetry when targets share a component: by cloud_RoleName, by a
    cloud_RoleInstance prefix (Container Apps replicas are named <app>--<revision>-...), or both."""
    clauses = []
    if target.get("appInsightsRole"):
        clauses.append(' and cloud_RoleName == "{}"'.format(target["appInsightsRole"].replace('"', "")))
    if target.get("appInsightsRoleInstancePrefix"):
        clauses.append(' and cloud_RoleInstance startswith "{}"'.format(target["appInsightsRoleInstancePrefix"].replace('"', "")))
    return "".join(clauses)


def capture_app_insights(az, steps, resources, out_dir, warn):
    results = {name: ([], []) for name in AI_QUERIES}
    for label, fraction, concurrency, start, end in steps:
        app = resources.get(label, {}).get("appInsights")
        if not app:
            continue
        role = role_filter(resources.get(label, {}))
        for name, template in AI_QUERIES.items():
            query = template.format(start=iso(start), end=iso(end), role=role)
            try:
                columns, rows = az.kql(app, query, start, end)
            except RuntimeError as e:
                warn(f"{label} c={concurrency} {name}: {e}")
                continue
            header, all_rows = results[name]
            if columns and not header:
                header.extend(["label", "fraction", "concurrency"] + columns)
            all_rows.extend([label, fraction, concurrency] + list(r) for r in rows)
    for name, (header, rows) in results.items():
        if header:
            write_csv(os.path.join(out_dir, name + ".csv"), header, rows)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("run_dir", help="A shard-sweep run directory (<out>/<yyyyMMdd-HHmmss>).")
    parser.add_argument("--resources", required=True, help="JSON mapping each sweep label to its sql, containerApp and appInsights ids.")
    parser.add_argument("--out", help="Output directory (default <run-dir>/server-metrics).")
    parser.add_argument("--sql-metrics", default=",".join(SQL_METRICS))
    parser.add_argument("--app-metrics", default=",".join(APP_METRICS))
    parser.add_argument("--no-app-insights", action="store_true")
    parser.add_argument("--az", default="az", help="Azure CLI command (default az).")
    args = parser.parse_args(argv)

    steps = load_steps(args.run_dir)
    with open(args.resources, encoding="utf-8-sig") as f:
        resources = json.load(f)
    missing = sorted({s[0] for s in steps} - set(resources))
    if missing:
        print(f"warning: no resources for label(s) {', '.join(missing)}", file=sys.stderr)

    out_dir = args.out or os.path.join(args.run_dir, "server-metrics")
    os.makedirs(out_dir, exist_ok=True)
    warnings = []

    def warn(message):
        warnings.append(message)
        print(f"warning: {message}", file=sys.stderr)

    az = Az(args.az)
    header = ["label", "fraction", "concurrency", "resource", "metric", "avg", "max", "points"]
    summary_header = ["label", "fraction", "concurrency", "metric", "resources", "meanAvg", "hottestAvg", "hottestResource", "peakMax", "skew"]

    sql_metrics = [m for m in args.sql_metrics.split(",") if m]
    sql = capture_metrics(az, steps, resources, "sql", sql_metrics, warn)
    # sqlAux (e.g. a shard catalog) is reported per database but kept out of the shard mean and skew.
    sql_aux = capture_metrics(az, steps, resources, "sqlAux", sql_metrics, warn)
    write_csv(os.path.join(out_dir, "sql-metrics.csv"), header, sql + sql_aux)
    write_csv(os.path.join(out_dir, "sql-summary.csv"), summary_header, summarize(sql))

    app = capture_metrics(az, steps, resources, "containerApp", [m for m in args.app_metrics.split(",") if m], warn)
    write_csv(os.path.join(out_dir, "app-metrics.csv"), header, app)

    if not args.no_app_insights:
        capture_app_insights(az, steps, resources, out_dir, warn)

    with open(os.path.join(out_dir, "warnings.txt"), "w", encoding="utf-8") as f:
        f.write("\n".join(warnings) + ("\n" if warnings else ""))
    print(f"{len(steps)} steps; {len(sql)} SQL rows, {len(app)} app rows, {len(warnings)} warnings. Output: {out_dir}")


if __name__ == "__main__":
    main()
