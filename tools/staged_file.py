"""Stage bytes beside their destination before an atomic replace or exclusive link."""

from contextlib import contextmanager, suppress
from pathlib import Path
import tempfile


@contextmanager
def staged_file(directory, chunks, *, prefix="tmp", keep_link=False):
    """Yield a closed file. The caller moves it or keeps a separate hard link."""
    stream = tempfile.NamedTemporaryFile(dir=directory, prefix=prefix, delete=False)
    pending = Path(stream.name)
    try:
        for chunk in chunks:
            stream.write(chunk)
        stream.flush()
        stream.close()
        yield pending
    except BaseException:
        # A secondary close or cleanup failure must not obscure the original fault.
        with suppress(OSError):
            stream.close()
        with suppress(OSError):
            pending.unlink(missing_ok=True)
        raise
    else:
        if keep_link:
            pending.unlink()
