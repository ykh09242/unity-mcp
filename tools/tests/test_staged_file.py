"""Publication faults use real temporary files and leave the destination reusable."""

import hashlib
import io
import json
import os
from pathlib import Path
import subprocess
import tempfile

import pytest

from tools import check_workflows, native_test_inputs
from tools.experiments import heldout_unity_workflows as study


def test_direct_non_deleting_temporary_files_have_reviewed_cleanup():
    # New tool writers should use staged_file. The server and standalone launcher
    # have separate packaging and distinct locking, probe or publication contracts.
    direct = subprocess.check_output(
        [
            "git",
            "grep",
            "-c",
            "-E",
            r"(NamedTemporaryFile|mkstemp)\s*\(",
            "--",
            "*.py",
            ":!**/tests/**",
            ":!tools/staged_file.py",
        ],
        cwd=check_workflows.ROOT,
        text=True,
    )
    assert sorted(direct.splitlines()) == sorted(
        [
            "Server/src/cli/utils/play_scenario_artifact_io.py:1",
            "Server/src/cli/utils/play_scenario_soak_baselines.py:1",
            "Server/src/core/local_auth.py:1",
            "Server/src/services/verification/portable_candidate.py:1",
            "mcp_source.py:1",
        ]
    )


@pytest.mark.parametrize("publisher", ["cache", "refresh", "heldout"])
@pytest.mark.parametrize("fault", ["write", "flush", "close", "publication", "multiple"])
def test_failed_publication_keeps_first_error_and_allows_retry(
    tmp_path, monkeypatch, publisher, fault
):
    directory = tmp_path / "destination"
    directory.mkdir()
    path = directory / "output"
    neighbor = directory / "neighbor"
    neighbor.write_bytes(b"untouched")
    content = b"new content"
    checksum = hashlib.sha256(content).hexdigest()
    if publisher == "cache":
        monkeypatch.setitem(check_workflows.CHECKSUMS, "fixture", checksum)
        monkeypatch.setattr(check_workflows, "urlopen", lambda *a, **kw: io.BytesIO(content))

        def publish():
            check_workflows.verified_archive(directory, "fixture", path.name, True)

    elif publisher == "refresh":
        source = tmp_path / "input"
        source.write_bytes(content)
        path.write_bytes(b"previous")
        previous = native_test_inputs.digest(path)

        def publish():
            native_test_inputs.apply_refresh([(source, path, checksum, previous)])

    else:

        def publish():
            study.write_json(path, {"value": "new content"})

    def snapshot():
        return {item.name: item.read_bytes() for item in directory.iterdir()}

    before = snapshot()
    original = tempfile.NamedTemporaryFile

    def failing_file(*args, **kwargs):
        stream = original(*args, **kwargs)
        for operation in ("write", "flush", "close"):
            if operation == fault or fault == "multiple" and operation in ("write", "close"):
                method = getattr(stream, operation)

                def fail(*a, method=method, operation=operation, **kw):
                    method(*a, **kw)
                    raise OSError(operation)

                setattr(stream, operation, fail)
        return stream

    def fail_publication(*args):
        raise OSError("publication")

    with monkeypatch.context() as patch:
        patch.setattr(tempfile, "NamedTemporaryFile", failing_file)
        if fault == "publication":
            patch.setattr(os, "link", fail_publication)
            patch.setattr(Path, "replace", fail_publication)
        if fault == "multiple":
            unlink = Path.unlink

            def failed_cleanup(self, **kwargs):
                unlink(self, **kwargs)
                raise OSError("cleanup")

            patch.setattr(Path, "unlink", failed_cleanup)
        with pytest.raises(OSError, match="write" if fault == "multiple" else fault):
            publish()
    assert snapshot() == before
    publish()
    assert set(snapshot()) == {neighbor.name, path.name}
    assert neighbor.read_bytes() == b"untouched"
    if publisher == "heldout":
        assert json.loads(path.read_bytes()) == {"value": "new content"}
        with pytest.raises(FileExistsError):
            study.write_json(path, {"value": "overwrite"})
        assert json.loads(path.read_bytes()) == {"value": "new content"}
        assert set(snapshot()) == {neighbor.name, path.name}
    else:
        assert path.read_bytes() == content
