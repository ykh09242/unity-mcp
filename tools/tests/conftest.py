"""Keep tools.* imports independent of collection order and the caller's cwd."""

from pathlib import Path
import sys

# The harness launches in Server with tools/ on PYTHONPATH. Both direct
# module imports and package-qualified ones must work in a single-file run.
# Keep the tools test package ahead of other packages also named tests.
REPOSITORY = str(Path(__file__).resolve().parents[2])
if REPOSITORY not in sys.path:
    sys.path.append(REPOSITORY)
