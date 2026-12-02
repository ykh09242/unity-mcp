"""Report the linked SQLite release and distinguish upstream fixes from vendor backports."""

import pytest

from core.sqlite_runtime import wal_reset_fix


@pytest.mark.parametrize(
    "version,expected",
    [
        ("3.44.5", "verify_vendor_backport"),
        ("3.44.6", "upstream_fixed"),
        ("3.45.0", "verify_vendor_backport"),
        ("3.50.4", "verify_vendor_backport"),
        ("3.50.7", "upstream_fixed"),
        ("3.51.2", "verify_vendor_backport"),
        ("3.51.3", "upstream_fixed"),
        ("3.54.1", "upstream_fixed"),
        ("vendor-build", "verify_vendor_backport"),
    ],
)
def test_upstream_wal_reset_fix_release_branches(version, expected):
    assert wal_reset_fix(version) == expected
