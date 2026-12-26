"""Export pinned experiment products with the commit's own archive attributes."""

from io import BytesIO
import os
import re
import subprocess
import tempfile
from zipfile import ZipFile

from tools.staged_file import staged_file


def committed_archive(root, revision, scope, format_name):
    """Read the original objects without local attributes, filters or replacement refs."""
    if not re.fullmatch(r"[0-9a-f]{40}", revision):
        raise ValueError("Expected a full experiment commit SHA")
    env = {key: value for key, value in os.environ.items() if not key.startswith("GIT_")}
    # Only discovery needs the caller's safe.directory configuration. Do not inherit
    # a hook's GIT_DIR or GIT_OBJECT_DIRECTORY when locating the selected repository.
    objects = subprocess.check_output(
        ["git", "rev-parse", "--path-format=absolute", "--git-path", "objects"],
        cwd=root,
        env=env | {key: value for key, value in os.environ.items() if key.startswith("GIT_CONFIG")},
    )
    env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GIT_ATTR_NOSYSTEM="1")
    # Even without --worktree-attributes, Git consults the repository's info/attributes.
    # A bare repository has its own metadata and needs no checkout or copied object store.
    with tempfile.TemporaryDirectory(prefix="experiment-export-") as bare:
        subprocess.run(
            ["git", "init", "--quiet", "--bare", "--template=", "--object-format=sha1"],
            cwd=bare,
            env=env,
            check=True,
        )
        env["GIT_OBJECT_DIRECTORY"] = os.fsdecode(objects.rstrip(b"\r\n"))
        # The published wire and heartbeat receipts hash Git's auto-CRLF export.
        # Explicit text/eol, binary and export-ignore rules still come from the pin.
        return subprocess.check_output(
            [
                "git",
                "-c",
                "core.autocrlf=true",
                "-c",
                "core.eol=crlf",
                "-c",
                f"core.attributesFile={os.devnull}",
                "archive",
                f"--format={format_name}",
                revision,
                "--",
                scope,
            ],
            cwd=bare,
            env=env,
        )


def product_zip(root, revision, scope, path, *, prepare=False):
    """Create or recheck the archive and extracted files without rewriting existing evidence."""
    directory = path.parent
    extracted = directory / scope
    cached = path.exists()
    if cached:
        with ZipFile(path) as archive:
            if archive.comment != revision.encode("ascii"):
                raise ValueError(f"Product archive does not match commit {revision}: {path}")
    elif not prepare or extracted.exists():
        raise ValueError(f"The existing product package has no Git archive: {extracted}")

    data = committed_archive(root, revision, scope, "zip")
    with ZipFile(BytesIO(data)) as source:
        if source.comment != revision.encode("ascii"):
            raise ValueError("Unexpected product revision")
        if cached:
            # Container metadata can differ across platforms. Check each member instead.
            with ZipFile(path) as archive:
                if (
                    archive.comment != source.comment
                    or sorted(archive.namelist()) != sorted(source.namelist())
                    or any(
                        archive.read(item) != source.read(item.filename)
                        for item in archive.infolist()
                    )
                ):
                    raise ValueError(f"Cached archive differs from commit {revision}: {path}")
        else:
            with staged_file(directory, (data,), keep_link=True) as pending:
                os.link(pending, path)
        if prepare and not extracted.exists():
            source.extractall(directory)
        for item in source.infolist():
            if item.is_dir():
                continue
            target = directory / item.filename
            if (
                target.resolve() != target.absolute()
                or not target.is_file()
                or target.read_bytes() != source.read(item)
            ):
                raise ValueError(f"Extracted product differs from commit: {item.filename}")
