import contextlib
import importlib.util
import io
import pathlib
import unittest
from unittest.mock import patch


spec = importlib.util.spec_from_file_location('drain', pathlib.Path(__file__).resolve().parents[1] / 'tools' / 'spectator-drain.py')
drain = importlib.util.module_from_spec(spec)
spec.loader.exec_module(drain)


class DrainChecks(unittest.TestCase):
    def setUp(self):
        output = contextlib.redirect_stdout(io.StringIO())
        output.__enter__()
        self.addCleanup(output.__exit__, None, None, None)

    def test_legacy_requires_matching_complete_hub_logs(self):
        boot = [
            '1970-01-01T00:00:01Z info: Microsoft.Hosting.Lifetime[0]',
            '1970-01-01T00:00:01Z       Application started.',
        ]
        connected = [
            '1970-01-01T00:00:02Z info: Spectator[0]',
            '1970-01-01T00:00:02Z       [user:111] Connected',
        ]
        disconnected = [
            '1970-01-01T00:00:04Z info: Spectator[0]',
            '1970-01-01T00:00:04Z       [user:111] User disconnected',
        ]
        self.assertRaises(RuntimeError, drain.hub_states, connected, 1)
        self.assertRaises(RuntimeError, drain.hub_states, boot + disconnected, 1)
        counts, _ = drain.hub_states(boot + connected * 2 + disconnected, 1)
        self.assertEqual(counts[111], 1)

    def test_bootstrap_blocks_live_and_unknown_attempts_until_expiry(self):
        rows = [(i, i, 90, 0) for i in range(1, 6)]
        with patch.object(drain, 'hub_states', return_value=({1: 1, 2: 0, 3: 0}, {1: 5, 2: 107, 3: 184})), \
                patch.object(drain, 'run', side_effect=['', '\n\n\n\n{"ended_at": 123}\n']):
            self.assertEqual(drain.bootstrap(rows, 85, 450), {'unknown': 3, 'expired': 1, 'ended': 1, 'live_connection': 1})

    def test_no_prior_boot_without_reconnect_can_hide_a_recent_attempt(self):
        with patch.object(drain, 'hub_states', return_value=({}, {})), \
                patch.object(drain, 'run', side_effect=['', '\n\n']):
            self.assertEqual(drain.bootstrap([(1, 1, 77, 0), (2, 2, 200, 0)], 250, 450),
                             {'before_boot_no_reconnect': 1, 'unknown': 1})

    def test_heartbeat_must_be_current_and_complete(self):
        with patch.object(drain, 'attempts', return_value=[]), patch.object(drain.time, 'time', return_value=200):
            for line in ['invalid', 'a' * 32 + ' 195 0 0 0', 'a' * 32 + ' 201 0 0 0']:
                with patch.object(drain, 'run', return_value=line):
                    self.assertRaises(RuntimeError, drain.observe, 100, False)
            with patch.object(drain, 'run', return_value='a' * 32 + ' 199 3 4 2'):
                self.assertEqual(drain.observe(100, False)[0], 9)

    def test_no_readiness_if_gate_or_heartbeat_fails(self):
        with patch.object(drain.sys, 'argv', ['drain']), patch.object(drain, 'generation', return_value=('same', 1)), \
                patch.object(drain, 'gate') as gate, patch.object(drain.time, 'sleep'), \
                patch.object(drain, 'observe', return_value=(0, ('same', 10))):
            self.assertRaisesRegex(RuntimeError, 'heartbeat', drain.main)
            gate.side_effect = RuntimeError('gate')
            self.assertRaisesRegex(RuntimeError, 'gate', drain.main)

    def test_bootstrap_cannot_bypass_missing_heartbeat_on_new_releases(self):
        with patch.object(drain.sys, 'argv', ['drain', '--bootstrap']), patch.object(drain, 'generation', return_value=('same', 1)), \
                patch.object(drain, 'run', return_value='different'):
            self.assertRaisesRegex(RuntimeError, 'previous release', drain.main)

    def test_waits_for_contiguous_idle_window(self):
        clock = [0]
        observations = [1, 0, 1, 0, 0, 0, 0, 0, 0]
        def sample(*args):
            return observations.pop(0), ('same', clock[0])
        with patch.object(drain.sys, 'argv', ['drain']), patch.object(drain, 'generation', return_value=('same', 1)), \
                patch.object(drain, 'gate') as gate, patch.object(drain, 'observe', side_effect=sample), \
                patch.object(drain.time, 'monotonic', side_effect=lambda: clock[0]), \
                patch.object(drain.time, 'sleep', side_effect=lambda n: clock.__setitem__(0, clock[0] + n)):
            self.assertEqual(drain.main(), 0)
            self.assertEqual(clock[0], 16)
            self.assertEqual(gate.call_count, 10)


if __name__ == '__main__':
    unittest.main()
