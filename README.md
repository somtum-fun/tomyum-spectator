# tomyum-spectator

ppy's [osu-server-spectator](https://github.com/ppy/osu-server-spectator) (osu!lazer's multiplayer,
spectating, online presence and replay saving) built for TomYum. The Dockerfile clones ppy's source
at a pinned commit and changes it in three small ways:

1. **Replays on disk.** Lazer replays are written to `REPLAYS_PATH` (the website's
   `public/uploads/replay`, where osu-web reads them and TomYum's circleguard checks them) instead
   of Amazon S3, which ppy's build always uses. Files are named by the website score id.
2. **Database password.** The MySQL connection takes its password from `DB_PASS`, like ppy's score
   processor (ppy's own deployment authenticates otherwise).
3. **Presence for TomYum.** `TomYumPresencePublisher.cs` writes who's online on lazer and what
   they're doing to Redis (`tomyum:lazer-presence`, every 5 seconds). TomYum merges it with stable
   players and website visitors: the staff panel's online list, Discord's `/online` and status
   message, `!alert`, and the website's online graph.
4. **Pauses for osu!dan.** `TomYumPauseTracker.cs` tells whether a lazer play was paused (lazer sends no
   pause action; a pause leaves its frames permanently behind the clock). At the end of each play,
   `tomyum:lazer-play:<score token>` gets `{pauses, paused_ms, bundles, rate, started_at, ended_at}` for a
   day. `rate` is null when a mod changes the speed during the play (Wind Up/Down, Adaptive Speed): then the
   pause numbers can't be trusted.

5. **Custom rulesets and `DR` (`osu!droid`).** `TomYumRulesets.cs` lets rooms, user styles and spectating use the custom
   lazer rulesets TomYum's website pins (`tomyum_custom_rulesets`, ids 10 and up): the pinned DLL is downloaded, checked
   against its SHA-256 and loaded beside osu!'s libraries (re-read every minute, so a new pin is picked up). Ruleset 0
   (`TomYumOsuRuleset`) also registers TumThai's `osu!droid` (`DR`) mod and its `precise_timing` setting so realtime
   multiplayer and spectating accept `DR` plays.

6. **Stable players, watched from lazer (experimental).** `TomYumStableSpectate.cs` adds `TomYumWatchStablePlayers`
   to MetadataHub: TumThai with "Show osu!(stable) players" on calls it, and then gets the osu!(stable) players
   online (online list and friends) and can spectate them, with their frames from TomYum's `tomyum.stable-spectate`
   plugin over Redis. See the plugin's README in TomYum (`plugins/tomyum-stable-spectate`).

## Building

TomYum's production compose builds it from a checkout next to TomYum:

```
git clone https://github.com/somtum-fun/tomyum-spectator ~/tomyum-spectator
# deploy/production/.env: SPECTATOR_PATH=../../../tomyum-spectator (the default)
docker compose build spectator
```

`SPECTATOR_REF` (a build argument) is the ppy commit it builds; each `sed` step checks that the
line it changes is still there, so an update of ppy's code that moved it fails the build instead of
silently skipping a change.

Settings are ppy's (`DB_HOST`, `DB_USER`, `DB_PASS`, `REDIS_HOST`, `SHARED_INTEROP_*`,
`SAVE_REPLAYS=true`, `REPLAYS_PATH`, …); see TomYum's `deploy/production/docker-compose.yml` and
`docs/lazer.md`.

## Replay and multiplayer diagnostics

Search the spectator logs for `Replay outcome=`. A `saved` event comes after the encoder finishes and the database update returns. A custom replay that the encoder can't write logs `encoding_skipped` and leaves the replay flag alone. A pending count during connection cleanup means a stream was still open. It doesn't tell you whether a later retry saved the replay.

For a playlist error, look for `Playlist rejected`. If the server can't find the map, refresh the listing or choose another one. A checksum mismatch means the two copies differ. Try downloading the current version. The server validates and responds to every call. Consecutive identical rejections on one connection share a log entry for 30 seconds. The console drops the dispatcher's duplicate copy of an exception already logged by the hub filter.

### Run the checks

From this repository, build the patched source and run the tests in a disposable container. The tests cover playlist retries, replay saves, skipped custom encodes and a local ruleset ID that differs from the server's ID.

```sh
docker build --target build-env -t tomyum-spectator:tests .
docker run --rm --mount "type=bind,source=$PWD/tests,target=/checks,readonly" \
  tomyum-spectator:tests sh -ec '
    cd /src
    cp /checks/TomYum*Tests.cs osu.Server.Spectator.Tests/
    dotnet test osu.Server.Spectator.Tests -c Release
  '
```

If you have the TumThai sources, check both spectator clients as well.

```sh
tests/check-client-ids.sh ../osu-tumthai ../osu-tumthai-next
```


## Before replacing spectator

A restart discards any recordings still in memory. Check during a quiet period. Run the following on the Podman host with Python 3 and access to the production containers.

```sh
python3 tools/spectator-drain.py --snapshot
```

A snapshot always exits with code 2 when the probes succeed. It is advisory. The private heartbeat in `/dev/shm/tomyum-recordings` reports a process generation, UTC second, live buffers, hub handoffs and pending uploads. A missing or stale heartbeat blocks the deployment check.

1. Prepare the replacement and rollback image first. Confirm the website can temporarily pause issuing new score tokens. Keep existing play sessions, submissions, and web sockets open.
2. Have the deployment operator activate the website gate. The website reads the expiry at `/app/storage/app/spectator-drain-until` in its PHP container. The guard only checks this file. It never sets it or changes a service. Verify that the running website actually enforces the gate first.
3. Run `python3 tools/spectator-drain.py --timeout 90` while the gate is active. The guard requires a continuous 10-second idle window, a fresh advancing heartbeat, no recently issued attempts and at least 30 seconds left on the gate. This is a point-in-time check. Use its successful result immediately, keeping the gate in force until the replacement is ready.
4. If the guard exits nonzero, leave the running instance alone, release the gate and retry later. On success the operator still handles the rollout, readiness check and removal of the gate. Never use quiet logs alone to infer that recording has stopped.

The **first migration only** can add `--bootstrap` to either command. The guard accepts this only for the exact release immediately before the heartbeat. It checks outstanding attempts from an hour before startup onward and requires the current boot log. It accounts for completed streams and waits for disconnected buffers to expire. Reconnects without a corresponding end marker can leave abandoned attempts unresolved. The old build cannot prove that all older tokens are idle. Defer replacement if a long-running attempt or incomplete logging makes this uncertain.

Test the guard with `python3 -B tests/test_spectator_drain.py`. The .NET tests above also cover ranked results arriving late. The stage waits for each known finisher and allows up to three seconds when the finish state is unavailable.
