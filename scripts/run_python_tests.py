"""Run owned mock tests in a disposable source sandbox, never a real device."""
from pathlib import Path
import argparse
import shutil
import sys
import tempfile
import unittest

sys.dont_write_bytecode = True
ROOT = Path(__file__).resolve().parents[1]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--work-root", type=Path, default=ROOT / "test-results" / "temporary-sources")
arguments = parser.parse_args()
work_root = arguments.work_root.resolve()
work_root.mkdir(parents=True, exist_ok=True)
with tempfile.TemporaryDirectory(prefix="maono-public-tests-", dir=work_root) as directory:
    sandbox = Path(directory).resolve()
    assert sandbox.parent == work_root and sandbox.name.startswith("maono-public-tests-")
    for name in ("host", "diagnostics", "tests"):
        destination = sandbox / name
        destination.mkdir()
        for source in (ROOT / name).glob("*.py"):
            shutil.copy2(source, destination / source.name)
    # Tests may create bounded diagnostic logs/temporary fixtures beside their
    # source. The sandbox keeps those out of the repository and the user's app.
    sys.path.insert(0, str(sandbox))
    suite = unittest.defaultTestLoader.discover(str(sandbox / "tests"), pattern="test_*.py")
    result = unittest.TextTestRunner(verbosity=2).run(suite)
    success = result.wasSuccessful()
raise SystemExit(0 if success else 1)
