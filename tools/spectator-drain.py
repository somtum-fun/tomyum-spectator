#!/usr/bin/env python3
"""Read-only launch check. Run on the container host. Never starts/stops services or changes a gate."""
import argparse
import collections
import datetime as dt
import json
import re
import subprocess
import sys
import time

SPECTATOR = 'tomyum-spectator-1'
PRE_HEARTBEAT = '02ada77aebe1563505407493429d36c84e88299e5fcc3c42b0ec8ff8ec5791f2'
GRACE = 315  # ScoreBuffer expiry (300 s), plus sweep and scheduling margin.
HISTORY = 3600  # Include attempts that can straddle the previous boot.


def run(*args, data='', logs=False):
    result = subprocess.run(['sudo', '-n', 'podman', *args], input=data, text=True, timeout=12,
                            stdout=subprocess.PIPE, stderr=subprocess.STDOUT if logs else subprocess.PIPE)
    if result.returncode:
        raise RuntimeError('container probe failed')
    return result.stdout


def generation():
    stamp = run('inspect', '--format', '{{.State.Status}} {{.State.StartedAt}}', SPECTATOR).strip()
    m = re.fullmatch(r'running (\d{4}-\d\d-\d\d)[ T](\d\d:\d\d:\d\d)(?:\.\d+)?(?:Z| \+0000 UTC)', stamp)
    if not m:
        raise RuntimeError('spectator is not running or startup time is ambiguous')
    return stamp, int(dt.datetime.fromisoformat('T'.join(m.groups()) + '+00:00').timestamp())


def gate():
    run('exec', 'tomyum-php-1', 'php', '-r',
        'exit((int) @file_get_contents("/app/storage/app/spectator-drain-until") > time()+30 ? 0 : 1);')


def attempts(since):
    sql = f"""SET time_zone = '+00:00';
    START TRANSACTION READ ONLY;
    SELECT id,user_id,UNIX_TIMESTAMP(created_at),IF(score_id IS NULL,0,UNIX_TIMESTAMP(updated_at))
    FROM osu.score_tokens WHERE created_at >= FROM_UNIXTIME({int(since)})
    AND (score_id IS NULL OR updated_at >= UTC_TIMESTAMP() - INTERVAL 60 SECOND);
    ROLLBACK;"""
    rows = run('exec', '-i', 'tomyum-db-1', 'sh', '-c',
               'MYSQL_PWD="$MYSQL_ROOT_PASSWORD" exec mysql -uroot -BN', data=sql)
    return [tuple(map(int, row.split())) for row in rows.splitlines()]


def hub_states(lines, boot):
    counts, last = collections.Counter(), {}
    startup = 0
    category = ''
    for line in lines:
        parts = line.split(maxsplit=1)
        if len(parts) != 2:
            continue
        stamp, text = parts
        if text.startswith(('info: ', 'warn: ', 'fail: ', 'crit: ', 'dbug: ', 'trce: ')):
            category = text.split()[1]
            continue
        if category.startswith('Microsoft.Hosting.Lifetime') and text.startswith('Application started'):
            startup += 1
            when = dt.datetime.fromisoformat(stamp[:19] + '+00:00').timestamp()
            if not boot <= when < boot + 60:
                raise RuntimeError('startup log mismatch')
        if category != 'Spectator[0]':
            continue
        m = re.fullmatch(r'\[user:(\d+)\] (Connected|User disconnected)', text.strip())
        if m:
            user = int(m[1])
            counts[user] += 1 if m[2] == 'Connected' else -1
            if counts[user] < 0:
                raise RuntimeError('unbalanced hub log')
            last[user] = int(dt.datetime.fromisoformat(stamp[:19] + '+00:00').timestamp())
    if startup != 1:
        raise RuntimeError('full current-boot log required')
    return counts, last


def bootstrap(rows, boot, now):
    if now - boot > 23 * 3600:
        raise RuntimeError('legacy bootstrap window exceeded')
    counts, last = hub_states(run('logs', '-t', '--since', str(boot), SPECTATOR, logs=True).splitlines(), boot)
    pending = [(key, uid, started) for key, uid, started, submitted in rows if not submitted]
    if len(pending) > 1000:
        raise RuntimeError('too many pending attempts')
    # Pipe commands on stdin. No user IDs, tokens or individual results are printed.
    queries = ''.join(f'GET tomyum:lazer-play:{key}\n' for key, _, _ in pending)
    markers = run('exec', '-i', 'tomyum-redis-1', 'redis-cli', '--raw', data=queries).splitlines() if pending else []
    if len(markers) != len(pending):
        raise RuntimeError('incomplete Redis response')
    result = collections.Counter()
    for (_, user, started), marker in zip(pending, markers):
        if marker:
            ended = int(json.loads(marker)['ended_at'])
            if started <= ended <= now - 45:
                result['ended'] += 1
                continue
        # A disconnect from one overlapping connection is insufficient. Require a full
        # interval with no live connections after the last relevant activity.
        if user in last and counts[user] == 0 and max(started, last[user]) <= now - GRACE:
            result['expired'] += 1
        elif started < boot and user not in last and started <= now - GRACE:
            result['before_boot_no_reconnect'] += 1
        else:
            result['unknown'] += 1
            if counts.get(user, 0) > 0:
                result['live_connection'] += 1
    return result


def observe(boot, legacy):
    now = int(time.time())
    rows = attempts(boot - HISTORY if legacy else now - 60)
    recent = sum(max(started, submitted) > now - 45 for _, _, started, submitted in rows)
    if legacy:
        result = bootstrap(rows, boot, now)
        print(f"recent={recent} ended={result['ended']} expired={result['expired']} "
              f"before_boot_no_reconnect={result['before_boot_no_reconnect']} unresolved={result['unknown']} "
              f"with_live_connection={result['live_connection']}", flush=True)
        return recent + result['unknown'], None
    line = run('exec', SPECTATOR, 'cat', '/dev/shm/tomyum-recordings').strip()
    if not re.fullmatch(r'[0-9a-f]{32} \d+ \d+ \d+ \d+', line):
        raise RuntimeError('invalid heartbeat')
    instance, *values = line.split()
    stamp, buffered, handoffs, uploads = map(int, values)
    if not boot <= stamp <= time.time() or time.time() - stamp > 4:
        raise RuntimeError('stale heartbeat')
    print(f'recent={recent} buffered={buffered} handoffs={handoffs} uploads={uploads}', flush=True)
    return recent + buffered + handoffs + uploads, (instance, stamp)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--bootstrap', action='store_true', help='one-time migration from the pre-heartbeat build')
    parser.add_argument('--snapshot', action='store_true', help='advisory only, never grants readiness')
    parser.add_argument('--timeout', type=int, default=90)
    args = parser.parse_args()
    initial, boot = generation()
    if args.bootstrap:
        digest = run('exec', SPECTATOR, 'sha256sum', '/app/osu.Server.Spectator.dll').split()[0]
        if digest != PRE_HEARTBEAT:
            raise RuntimeError('bootstrap permitted only on the previous release')
    if args.snapshot:
        observe(boot, args.bootstrap)
        print('Advisory only. No readiness granted.')
        return 2
    deadline = time.monotonic() + args.timeout
    quiet = previous = None
    while time.monotonic() < deadline:
        gate()
        busy, pulse = observe(boot, args.bootstrap)
        if generation()[0] != initial:
            raise RuntimeError('spectator restarted while draining')
        if previous and (pulse[0] != previous[0] or pulse[1] <= previous[1]):
            raise RuntimeError('heartbeat stopped or process changed')
        previous = pulse
        quiet = None if busy else (quiet or time.monotonic())
        if quiet is not None and time.monotonic() - quiet >= 10:
            gate()
            if time.monotonic() < deadline:
                print('Drain checks passed. Keep the issuance gate active until ready.')
                return 0
        time.sleep(2)
    raise RuntimeError('timeout, leave spectator running')


if __name__ == '__main__':
    try:
        sys.exit(main())
    except Exception as error:
        # No subprocess output or raw data in the operator log.
        print('Drain blocked:', str(error) if isinstance(error, RuntimeError) else type(error).__name__, file=sys.stderr)
        sys.exit(1)
