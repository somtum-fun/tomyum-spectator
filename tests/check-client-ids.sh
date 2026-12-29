#!/bin/sh
# Run with the stable and Next TumThai source trees. No accounts or game runtime needed.
set -eu
if [ "$#" -eq 0 ]; then
    echo "Usage: $0 /path/to/osu-tumthai /path/to/osu-tumthai-next" >&2
    exit 2
fi

for root in "$@"; do
    client="$root/osu.Game/Online/Spectator/SpectatorClient.cs"
    rulesets="$root/osu.Game/Online/SomtumCustomRulesets.cs"
    grep -Fq 'currentState.RulesetID = SomtumCustomRulesets.ServerIdOf(score.ScoreInfo.Ruleset);' "$client" &&
        grep -Fq 'return Current?.Submittable(ruleset)?.ID ?? -1;' "$rulesets" ||
        { echo "Review the spectator ruleset ID mapping in $root" >&2; exit 1; }
    if grep -Eq 'currentState\.RulesetID\s*=\s*score\.ScoreInfo\.(RulesetID|Ruleset\.OnlineID)' "$client"; then
        echo "Local ruleset ID used for spectator state in $root" >&2
        exit 1
    fi
    echo "Spectator uses the server ruleset ID in $root"
done
