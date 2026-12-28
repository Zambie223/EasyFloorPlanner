"""Summarises observe-mode recordings (Run-SelfTest.ps1 -Observe), one or more run folders side by side.

Usage: python tools/analyze_observe.py <run folder> [<run folder> ...] [--worst N] [--customer ID]
Checks every customer on its own (did it reach its table, eat and leave through the door?) and every
walk against the shortest possible path. Standard library only.
"""
import argparse, collections, csv, math, os, statistics as st

def load(run, name):
    p = os.path.join(run, name)
    if not os.path.exists(p):
        return []
    with open(p, encoding='utf-8-sig', newline='') as f:
        return list(csv.DictReader(f))

def num(r, *keys):
    for k in keys:
        try:
            r[k] = float(r[k])
        except (ValueError, TypeError):
            r[k] = math.nan
    return r

def q(v, p):
    v = sorted(x for x in v if not math.isnan(x))
    return v[min(len(v) - 1, int(p * len(v)))] if v else math.nan

def dist(v, unit=''):
    v = [x for x in v if not math.isnan(x)]
    return f"n={len(v)} median {q(v,.5):.1f}{unit}, p90 {q(v,.9):.1f}, max {max(v):.1f}" if v else 'n=0'

def analyse(run, worst, only):
    print(f"\n===== {os.path.basename(run.rstrip('/'))} =====")
    legs = [num(r, 't0', 'tArrive', 't1', 'sx', 'sz', 'tx', 'tz', 'ex', 'ez', 'shortest', 'walked', 'maxStill',
                'repaths', 'warps', 'jumps', 'offMesh') for r in load(run, 'observe-legs.csv')]
    choices = [num(r, 't', 'pickWalk', 'bestWalk', 'straightWalk', 'gridPick', 'pickX', 'pickZ') for r in load(run, 'observe-choices.csv')]
    events = [num(r, 't', 'x', 'z', 'toX', 'toZ') for r in load(run, 'observe-events.csv')]
    crowd = [num(r, 't', 'timeOfDay', 'scheduled', 'customers', 'walking', 'frames', 'worstFrameMs', 'queueing', 'leaving') for r in load(run, 'observe-crowd.csv')]
    door = next((num(r, 'x', 'z') for r in load(run, 'observe-map.csv') if r['kind'] == 'door'), None)
    if crowd:
        print(f"day {crowd[-1]['t']:.0f} s; customers at once: max {max(c['customers'] for c in crowd):.0f}; walking at once: max "
              f"{max(c['walking'] for c in crowd):.0f}; queueing max {max(c['queueing'] for c in crowd):.0f}; leaving max {max(c['leaving'] for c in crowd):.0f}; "
              f"FPS median {q([c['frames'] for c in crowd],.5):.0f}, worst frame p90 {q([c['worstFrameMs'] for c in crowd],.9):.0f} ms")
    kinds = collections.Counter(e['kind'] for e in events)
    print('events:', dict(kinds), '| desk rings', kinds.get('ring', 0))

    by = collections.defaultdict(list)
    for l in legs:
        by[l['customer']].append(l)
    status = collections.defaultdict(list)
    for r in load(run, 'observe-customers.csv'):
        s = status[r['customer']]
        if not s or s[-1][1] != r['status']:
            s.append((float(r['t']), r['status']))
    gone = {e['view']: e for e in events if e['kind'] == 'gone'}

    print('\nper walk (arrived walks; excess = walked - shortest; stall = longest standstill on the way):')
    for k in ('table', 'buffet', 'return', 'queue', 'leave'):
        ls = [l for l in legs if l['kind'] == k]
        done = [l for l in ls if l['tArrive'] >= 0 and l['shortest'] > 1]
        ends = collections.Counter(l['endReason'].split(':')[0] for l in ls if l['tArrive'] < 0)
        print(f"  {k:7} {len(ls):4} walks, not arrived {sum(ends.values())} {dict(ends)}; path status {dict(collections.Counter(l['pathStatus'] for l in ls))}")
        use = done if k != 'leave' else [l for l in ls if l['shortest'] > 1]
        if use:
            print(f"          shortest: {dist([l['shortest'] for l in use])}")
            if k != 'leave':
                print(f"          excess:   {dist([l['walked'] - l['shortest'] for l in use])}")
                print(f"          seconds:  {dist([l['tArrive'] - l['t0'] for l in use])}")
            print(f"          stall:    {dist([l['maxStill'] for l in use], ' s')}; walks stalled >3 s: {sum(l['maxStill'] > 3 for l in use)}, >6 s: {sum(l['maxStill'] > 6 for l in use)}")
            print(f"          re-paths {sum(l['repaths'] for l in ls):.0f}, warps {sum(l['warps'] for l in ls):.0f}, jumps {sum(l['jumps'] for l in ls):.0f}, frames off the navmesh {sum(l['offMesh'] for l in ls):.0f}")

    # A buffet trip: consecutive buffet legs of one customer.
    trips = []
    for c, ls in by.items():
        cur = None
        for l in sorted(ls, key=lambda l: l['t0']):
            if l['kind'] == 'buffet':
                if cur is None:
                    cur = []
                    trips.append(cur)
                cur.append(l)
            else:
                cur = None
    if trips:
        walked = [sum(l['walked'] for l in t) for t in trips]
        # Several stops per trip are normal: the parts of a sundae come from different buffets.
        stops = [l for t in trips for l in t if l['tArrive'] >= 0]
        quit_ = [l for t in trips for l in t if l['tArrive'] < 0 and l['walked'] > 0.3]
        waits = [l['t1'] - l['tArrive'] for l in stops]
        print(f"\nbuffet trips: {len(trips)}; stops {len(stops)}, per trip {dict(sorted(collections.Counter(sum(l['tArrive'] >= 0 for l in t) for t in trips).items()))}")
        print(f"  walks redirected before arriving (item taken in passing, or gone): {len(quit_)}, tiles {sum(l['walked'] for l in quit_):.0f}; trips with one: {sum(any(l['tArrive'] < 0 and l['walked'] > 0.3 for l in t) for t in trips)}")
        print(f"  frozen at a buffet >1 s: {sum(x > 1 for x in waits)}, longest {max(waits):.1f} s")
        print(f"  walked per trip:  {dist(walked)}")
        print(f"  seconds per trip: {dist([t[-1]['t1'] - t[0]['t0'] for t in trips])}")
        print(f"  waited at buffet: {dist([l['t1'] - l['tArrive'] for t in trips for l in t if l['tArrive'] >= 0], ' s')}")
    first = {}
    for r in choices:
        if r['retarget'] == '0':
            first[(r['customer'], round(r['t'], 1))] = r
    allp = [r['pickWalk'] - r['bestWalk'] for r in choices]
    if allp:
        print(f"  all picks: {len(allp)}; extra walk against the best buffet: {dist(allp)}; picks >1 tile worse: {sum(x > 1 for x in allp)}")
    regret = [r['pickWalk'] - r['bestWalk'] for r in first.values()]
    if regret:
        print(f"  first picks: {len(regret)}; extra walk against the best buffet: {dist(regret)}; picks >1.5 tiles worse: {sum(x > 1.5 for x in regret)}; "
              f"unreachable picks: {sum(math.isnan(r['pickWalk']) for r in first.values())}")
        print(f"  grid vs real path length (picks): {dist([abs(r['gridPick'] - r['pickWalk']) for r in first.values()])}")

    # Every customer on its own.
    verdict = collections.Counter()
    bad = []
    for c, ls in by.items():
        ls.sort(key=lambda l: l['t0'])
        seq = ' '.join(s for _, s in status.get(c, []))
        g = gone.get(ls[0]['view'])
        problems = []
        if g is None:
            # The day ends the moment the last customer is gone, so that one's end isn't recorded.
            if not (door and ls[-1]['kind'] == 'leave' and ls[-1]['ez'] < door['z'] - 0.5):
                problems.append('still there at the end')
        else:
            leave = [l for l in ls if l['kind'] == 'leave']
            seat = next((l for l in ls if l['kind'] == 'table'), None)
            if 'Eating' not in seq:
                problems.append('never ate')
            if not leave or leave[-1]['walked'] < 1:
                problems.append('vanished without walking out')
            elif door and g['z'] > door['z'] - 0.5 :
                problems.append(f"vanished inside at ({g['x']:.1f}, {g['z']:.1f})")
        if any(l['warps'] for l in ls):
            problems.append('stuck and warped')
        if any(l['jumps'] for l in ls):
            problems.append('jumped')
        if any(l['kind'] == 'buffet' and l['tArrive'] >= 0 and l['t1'] - l['tArrive'] > 1 for l in ls):
            problems.append('froze at a buffet')
        if any(l['maxStill'] > 6 for l in ls):
            problems.append('stood still >6 s on the way')
        if any(l['pathStatus'] != 'PathComplete' for l in ls):
            problems.append('no complete path')
        if any(l['kind'] in ('table', 'buffet', 'return') and l['tArrive'] >= 0 and l['walked'] > 1.5 * l['shortest'] + 3 for l in ls):
            problems.append('long detour')
        for p in problems or ['OK']:
            verdict[p.split(' at (')[0]] += 1
        if problems:
            bad.append((c, problems))
    print(f"\nper customer: {len(by)} customers")
    for k, n in verdict.most_common():
        print(f"  {n:4} {k}")
    for c, p in bad[:worst]:
        print(f"    {c}: {', '.join(p)}")
    if only:
        for l in by.get(only, []):
            print({k: l[k] for k in ('kind', 't0', 'tArrive', 't1', 'sx', 'sz', 'tx', 'tz', 'ex', 'ez', 'shortest', 'walked', 'maxStill', 'repaths', 'warps', 'jumps', 'endReason')})
        print(status.get(only))

if __name__ == '__main__':
    a = argparse.ArgumentParser(description=__doc__)
    a.add_argument('runs', nargs='+')
    a.add_argument('--worst', type=int, default=10)
    a.add_argument('--customer')
    x = a.parse_args()
    for r in x.runs:
        analyse(r, x.worst, x.customer)
