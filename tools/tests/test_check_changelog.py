"""Offline mutation tests for the beta release index."""

import pytest

from tools import check_changelog as checker

HISTORY = [
    ("123456789", "fix(ui): first"),
    (checker.SQUASH, "fix: combined"),
    ("abcdef123", "perf(graph): last"),
]
NESTED = ["fix(model): source bytes", "test(model): failure"]
TEXT = """cover all 3 commits from the 2.7.0 tag through `abcdef123`, the 2 changes combined in `549fdbba3`.
<details>
<summary>One (2)</summary>

- `123456789` · Fix · ui — first
- `549fdbba3` · Fix — combined
  - Fix · model — source `bytes`
  - Test · model — failure. Also tested recovery.
</details>
<details>
<summary>Two (1)</summary>

- `abcdef123` · Performance · graph — last
</details>
"""


@pytest.fixture(autouse=True)
def small_categories(monkeypatch):
    monkeypatch.setattr(checker, "CATEGORIES", ("One", "Two"), raising=False)


def test_exact_history_with_changelog_only_tail():
    checker.validate(TEXT, HISTORY, NESTED, [("last", ["CHANGELOG.md"])])


@pytest.mark.parametrize(
    ("before", "after"),
    [
        ("all 3", "all 4"),
        ("One (2)", "One (1)"),
        ("123456789", "549fdbba3"),
        ("123456789", "333333333"),
        (" — first", " — wrong"),
        ("- `abcdef123` · Performance · graph — last", ""),
        ("the 2 changes", "the 3 changes"),
        ("  - Fix · model — source `bytes`\n", ""),
        ("  - Test · model — failure.", "  - Test · model — extra."),
        ("through `abcdef123`", "through `549fdbba3`"),
    ],
)
def test_fails_on_history_drift(before, after):
    with pytest.raises(ValueError):
        checker.validate(TEXT.replace(before, after), HISTORY, NESTED, [])


def test_detects_wrong_order_in_a_group():
    with pytest.raises(ValueError, match="order"):
        checker.validate(TEXT, [HISTORY[1], HISTORY[0], HISTORY[2]], NESTED, [])


@pytest.mark.parametrize("paths", [[], ["Server/src/main.py"], ["CHANGELOG.md", "docs/notes.md"]])
def test_no_other_changes_may_follow_the_cutoff(paths):
    with pytest.raises(ValueError, match="cutoff"):
        checker.validate(TEXT, HISTORY, NESTED, [("next", paths)])


@pytest.mark.parametrize(
    "variant",
    [
        TEXT.replace("Two (1)", "One (1)"),
        "  - Fix · model — source `bytes`\n\n" + TEXT,
        TEXT + "  * Fix · model — source `bytes`\n",
        TEXT + "  + Fix · model — source `bytes`\n",
        TEXT + "  1. Fix · model — source `bytes`\n",
        TEXT + "* `123456789` · Fix · ui — first\n",
        TEXT + "<details><summary>Empty (0)</summary></details>",
        TEXT + "  - Fix · model — source `bytes`\n",
        TEXT.replace("Two (1)", "Three (1)"),
        TEXT.replace("One (2)", "Extra (0)</summary>\n</details>\n<details>\n<summary>One (2)"),
        TEXT.replace(
            "  - Test · model — failure.",
            "   - Test · model — ignored.\n  - Test · model — failure.",
        ),
    ],
)
def test_rejects_broken_workflow_groups_and_ungrouped_squash_rows(variant):
    with pytest.raises(ValueError):
        checker.validate(variant, HISTORY, NESTED, [])
