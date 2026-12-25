"""Synthetic server fixtures only. No account, container or active network required."""
import base64
import contextlib
import io
import os
from pathlib import Path
import subprocess
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).parent))
import peer_age as age


def key():
    return base64.b64encode(os.urandom(32)).decode()


class Tests(unittest.TestCase):
    def setUp(self):
        self.a, self.b, self.server = key(), key(), key()
        self.pin = dict(container="a"*64, interface="test0", client=age.digest(self.a),
                        server=age.digest(self.server), address="10.0.0.2")
        self.table = {"public-key": [self.server],
                      "allowed-ips": [self.a+" 10.0.0.2/32", self.b+" 10.0.0.3/32"],
                      "latest-handshakes": [self.a+" 699", self.b+" 997"],
                      "endpoints": [self.a+" (none)", self.b+" 192.0.2.1:42"]}

    def query(self, container, interface, field, until):
        self.assertEqual((self.pin["container"], "test0"), (container, interface))
        return self.table[field]

    def run_proof(self):
        return age.proof(self.pin, self.query, lambda: 1000)

    def test_exact_slot_and_conservative_floor(self):
        self.assertEqual(self.run_proof(), "SPECULA-AWG-2 "+age.digest(self.a)+" 300")
        self.pin.update(client=age.digest(self.b), address="10.0.0.3")
        self.assertEqual(self.run_proof(), "SPECULA-AWG-2 "+age.digest(self.b)+" 2")
        self.assertNotIn(self.b, self.run_proof())

    def test_never_requires_absent_endpoint_and_recheck(self):
        self.table["latest-handshakes"] = [self.a+" 0"]
        self.assertTrue(self.run_proof().endswith(" 2147483647"))
        self.table["endpoints"] = [self.a+" 192.0.2.1:42"]
        with self.assertRaises(ValueError):
            self.run_proof()
        self.table["endpoints"] = [self.a+" (none)"]
        def race(*args):
            if args[2] == "endpoints":
                self.table["latest-handshakes"] = [self.a+" 999"]
            return self.query(*args)
        with self.assertRaises(ValueError):
            age.proof(self.pin, race, lambda: 1000)

    def test_invalid_or_ambiguous_never_authorizes(self):
        for field, lines in [
            ("public-key", [self.b]), ("public-key", []),
            ("allowed-ips", [self.b+" 10.0.0.2/32"]),
            ("allowed-ips", [self.a+" 10.0.0.2/32, 10.0.0.3/32"]),
            ("allowed-ips", [self.a+" 10.0.0.2/32", self.b+" 10.0.0.0/24"]),
            ("latest-handshakes", [self.a+" 1001"]),
            ("latest-handshakes", [self.a+" 1", self.a+" 999"]),
            ("latest-handshakes", [self.a+" -1"]), ("latest-handshakes", [self.b+" 9"])]:
            with self.subTest(field=field), patch.dict(self.table, {field: lines}):
                with self.assertRaises(ValueError):
                    self.run_proof()

    def test_clock_jump(self):
        for end in (990, 1010):
            with self.assertRaises(ValueError):
                age.proof(self.pin, self.query, iter([1000, end]).__next__)

    def test_rejects_untrusted_execution_data(self):
        for change in ({"container": "--host=x"}, {"interface": "../x"},
                       {"client": "b"*64}, {"slot": "other"}):
            with self.assertRaises(ValueError):
                age.proof(self.pin | change, self.query, lambda: 1000)

    def test_docker_read_is_fixed_and_bounded(self):
        with patch.object(subprocess, "run") as run:
            run.return_value.stdout = b"one\n"
            self.assertEqual(age.read("a"*64, "test0", "public-key", age.time.monotonic()+2), ["one"])
            args, kw = run.call_args
            self.assertEqual(args[0], ["/usr/bin/docker", "--host=unix:///var/run/docker.sock",
                                      "exec", "a"*64, "awg", "show", "test0", "public-key"])
            self.assertNotIn("SSH_ORIGINAL_COMMAND", kw["env"])
            self.assertLessEqual(kw["timeout"], 2)
            self.assertEqual(kw["stdin"], subprocess.DEVNULL)
            with self.assertRaises(ValueError):
                age.read("a"*64, "test0", "dump", age.time.monotonic()+2)
            run.assert_called_once()

    def test_error_emits_nothing(self):
        output = io.StringIO()
        with patch.object(age, "binding", side_effect=ValueError(self.a)), \
                contextlib.redirect_stdout(output), contextlib.redirect_stderr(output):
            self.assertEqual(age.main(), 2)
        self.assertEqual(output.getvalue(), "")


if __name__ == "__main__":
    unittest.main()
