import os
import subprocess
import sys
import unittest
from unittest.mock import patch

from tools.command_center.safety import reader_process_matches


def _process_created(pid: int) -> int:
    try:
        from scripts.gc_watch import process_info

        return int(process_info(pid)["created"])
    except ImportError:
        import _winapi
        import ctypes

        handle = _winapi.OpenProcess(0x1000 | _winapi.SYNCHRONIZE, False, pid)
        try:
            get_times = ctypes.WinDLL("kernel32").GetProcessTimes
            ticks = ctypes.c_uint64
            get_times.argtypes = [ctypes.c_void_p, *([ctypes.POINTER(ticks)] * 4)]
            creation, exit_time, kernel_time, user_time = ticks(), ticks(), ticks(), ticks()
            if not get_times(handle, ctypes.byref(creation), ctypes.byref(exit_time), ctypes.byref(kernel_time), ctypes.byref(user_time)):
                raise OSError("GetProcessTimes failed")
            return int(creation.value)
        finally:
            _winapi.CloseHandle(handle)


@unittest.skipUnless(sys.platform == "win32", "reader receipts use Windows process creation times")
class ReaderIdentityTests(unittest.TestCase):
    def test_matches_only_the_live_process_recorded_by_gc_watch(self):
        with subprocess.Popen([sys.executable, "-c", "import sys; sys.stdin.buffer.read(1)"],
                              stdin=subprocess.PIPE) as peer:
            try:
                created = _process_created(peer.pid)
                with patch.dict(os.environ, {"SIMCC_PROBE": "on"}):
                    self.assertTrue(reader_process_matches(peer.pid, created))
                    self.assertFalse(reader_process_matches(peer.pid, created + 1))
                    self.assertFalse(reader_process_matches(peer.pid + 2**32, created))
                with patch.dict(os.environ, {"SIMCC_PROBE": "off"}):
                    self.assertFalse(reader_process_matches(peer.pid, created))
            finally:
                peer.communicate(b"x", timeout=5)
            # Popen still holds the exited process's handle here.
            with patch.dict(os.environ, {"SIMCC_PROBE": "on"}):
                self.assertFalse(reader_process_matches(peer.pid, created))
