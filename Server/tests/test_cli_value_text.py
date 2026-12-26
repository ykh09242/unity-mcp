"""Text typed on the command line can reach a string member unchanged.

The CLI cannot see the type of the member it writes. Reading 007 or 1_000 as a number changed
version labels and codes before the Editor saw them, and no form sent 1.10 or true as text.
"""

from click.testing import CliRunner
import pytest

from cli.main import cli

# What the value-guessing forms send. Text that is not JSON stays as typed, so the Editor
# converts it for a numeric member and keeps it for a string member.
GUESSED = [
    ("007", "007"),
    ("+5", "+5"),
    ("1_000", "1_000"),
    (".5", ".5"),
    ("5.", "5."),
    ("hello", "hello"),
    ('"007"', "007"),
    ("5", 5),
    ("5.0", 5.0),
    ("1.10", 1.1),
    ("1e3", 1000.0),
    ("true", True),
    ("false", False),
    ("null", None),
    ("[0,5,0]", [0, 5, 0]),
]
TEXT = ["007", "1.10", "1_000", "true", "null", "[0,5,0]", '"007"', " padded ", "nan", "a=b"]
NON_FINITE = ["nan", "NaN", "inf", "-inf", "Infinity", "-Infinity", "+infinity"]


@pytest.fixture
def requests(monkeypatch):
    sent = []

    def record(tool, params, *_arguments, **_options):
        sent.append((tool, params))
        return {"success": True, "data": {}}

    for name in ("component", "prefab", "graphics"):
        monkeypatch.setattr(f"cli.commands.{name}.run_command", record)
    return sent


def invoke(arguments, output="json"):
    return CliRunner().invoke(cli, ["--no-project-context", "--format", output, *arguments])


def same(sent, expected):
    return type(sent) is type(expected) and sent == expected


@pytest.mark.parametrize("typed,sent", GUESSED, ids=[typed for typed, _ in GUESSED])
def test_component_set_keeps_text_that_is_not_json(requests, typed, sent):
    result = invoke(["component", "set", "Label", "TMP_Text", "text", "--", typed])

    assert result.exit_code == 0, result.output
    assert same(requests[0][1]["value"], sent), requests[0][1]["value"]


@pytest.mark.parametrize("typed", ["1_000", "1.0_5", "1__2"])
def test_digit_separators_reach_the_component_member_for_typed_conversion(requests, typed):
    result = invoke(["component", "set", "Body", "Rigidbody", "mass", typed])
    assert result.exit_code == 0, result.output
    assert same(requests[0][1]["value"], typed)

    result = invoke(
        ["prefab", "modify", "Assets/P.prefab", "--set-property", f"Rigidbody.mass={typed}"]
    )
    assert result.exit_code == 0, result.output
    assert same(requests[1][1]["componentProperties"]["Rigidbody"]["mass"], typed)


@pytest.mark.parametrize("typed", TEXT)
def test_component_set_text_option_sends_the_value_unchanged(requests, typed):
    result = invoke(["component", "set", "Label", "TMP_Text", "text", "--text", "--", typed])

    assert result.exit_code == 0, result.output
    assert same(requests[0][1]["value"], typed), requests[0][1]["value"]


@pytest.mark.parametrize(
    "arguments,shown",
    [
        (["007"], '"007"'),
        (["5.0"], "5.0"),
        (["1.10"], "1.1"),
        (["true"], "true"),
        (["[0,5,0]"], "[0, 5, 0]"),
        (["--text", "1.10"], '"1.10"'),
        (["--text", "true"], '"true"'),
    ],
)
def test_component_set_confirmation_shows_the_sent_value(requests, arguments, shown):
    result = invoke(["component", "set", "Label", "TMP_Text", "text", *arguments], output="text")

    assert result.exit_code == 0, result.output
    assert f"Set TMP_Text.text = {shown}\n" in result.output


@pytest.mark.parametrize("typed", NON_FINITE)
@pytest.mark.parametrize(
    "command",
    [
        lambda typed: ["component", "set", "Body", "Rigidbody", "mass", "--", typed],
        lambda typed: [
            "prefab",
            "modify",
            "Assets/P.prefab",
            "--set-property",
            f"Rigidbody.mass={typed}",
        ],
    ],
    ids=["component set", "prefab modify"],
)
def test_unquoted_non_finite_number_is_still_refused(requests, command, typed):
    result = invoke(command(typed))

    assert result.exit_code == 1, result.output
    assert '"code": "invalid_json_input"' in result.output
    assert requests == []


@pytest.mark.parametrize("typed,sent", GUESSED, ids=[typed for typed, _ in GUESSED])
def test_prefab_set_property_keeps_text_that_is_not_json(requests, typed, sent):
    result = invoke(
        ["prefab", "modify", "Assets/P.prefab", "--set-property", f"Label::m_text={typed}"]
    )

    assert result.exit_code == 0, result.output
    assert same(requests[0][1]["componentProperties"]["Label"]["m_text"], sent)


@pytest.mark.parametrize("typed", TEXT)
def test_prefab_set_text_property_sends_the_value_unchanged(requests, typed):
    result = invoke(
        ["prefab", "modify", "Assets/P.prefab", "--set-text-property", f"Label::m_text={typed}"]
    )

    assert result.exit_code == 0, result.output
    assert same(requests[0][1]["componentProperties"]["Label"]["m_text"], typed)


def test_prefab_text_and_guessed_properties_share_one_request(requests):
    result = invoke(
        [
            "prefab",
            "modify",
            "Assets/P.prefab",
            "--set-property",
            "Rigidbody.mass=5",
            "--set-text-property",
            "Label::m_text=5",
            "--set-text-property",
            "Label.fontName=1.10",
            "--preview-only",
            "--preview-scope",
            "components",
        ]
    )

    assert result.exit_code == 0, result.output
    assert requests[0][1]["componentProperties"] == {
        "Rigidbody": {"mass": 5},
        "Label": {"m_text": "5", "fontName": "1.10"},
    }
    assert same(requests[0][1]["componentProperties"]["Rigidbody"]["mass"], 5)


@pytest.mark.parametrize("assignment", ["m_text", ".m_text=1", "Label.=1", "Label::a::b=1"])
def test_prefab_set_text_property_refuses_a_malformed_target(requests, assignment):
    result = invoke(["prefab", "modify", "Assets/P.prefab", "--set-text-property", assignment])

    assert result.exit_code == 2, result.output
    assert requests == []


@pytest.mark.parametrize(
    "command,option,text_option,key",
    [
        (["graphics", "feature-configure", "--index", "0"], "--prop", "--text-prop", "properties"),
        (["graphics", "pipeline-set-settings"], "--setting", "--text-setting", "settings"),
    ],
    ids=["feature-configure", "pipeline-set-settings"],
)
def test_graphics_text_pairs_send_the_value_unchanged(requests, command, option, text_option, key):
    arguments = [*command, option, "intensity", "1.5", option, "enabled", "true"]
    for typed in ("007", "1.10", "1_000", "true", "null", '"007"'):
        arguments += [text_option, f"tag{len(arguments)}", typed]

    result = invoke(arguments)

    assert result.exit_code == 0, result.output
    sent = requests[0][1][key]
    assert same(sent.pop("intensity"), 1.5) and sent.pop("enabled") is True
    assert list(sent.values()) == ["007", "1.10", "1_000", "true", "null", '"007"']


@pytest.mark.parametrize(
    "command,option,text_option,key",
    [
        (["graphics", "feature-configure", "--index", "0"], "--prop", "--text-prop", "properties"),
        (["graphics", "pipeline-set-settings"], "--setting", "--text-setting", "settings"),
    ],
    ids=["feature-configure", "pipeline-set-settings"],
)
def test_graphics_pairs_need_one_form_and_take_either(requests, command, option, text_option, key):
    neither = invoke(command)
    assert neither.exit_code == 2, neither.output
    assert f"{option} or {text_option}" in neither.output
    assert requests == []

    assert invoke([*command, option, "passTag", "007"]).exit_code == 0
    assert invoke([*command, text_option, "passTag", "007"]).exit_code == 0
    guessed, text = (params[key]["passTag"] for _, params in requests)
    assert same(guessed, 7) and same(text, "007")
