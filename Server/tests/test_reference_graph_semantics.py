"""Build context and conservative C# binding without an external compiler."""

from dataclasses import asdict
import pytest

from services.reference_graph.analysis import AnalysisIndex, Catalog, Facts, parse_csharp


def context(assembly="Game", references=(), defines=()):
    return {
        "state": "available",
        "assembly": assembly,
        "references": list(references),
        "defines": list(defines),
        "revision": "build-one",
        "target": "StandaloneWindows64",
        "assemblies_type": "Editor",
    }


def catalog():
    return Catalog(
        [
            {
                "guid": str(index) * 32,
                "path": f"Assets/Resources/{key}.prefab",
                "keys": [{"scheme": "resources", "value": key}],
            }
            for index, key in enumerate(("one", "two", "three"), 1)
        ]
    )


def facts(owner, source, build=None):
    return parse_csharp(owner, f"Assets/{owner}.cs", source, context=build or context())


def keys(index, owner="caller"):
    return {edge.key for edge in index.analyze(owner).edges}


def test_local_and_member_constant_declarators_follow_block_scope_and_external_changes():
    source = """using UnityEngine;
class Use {
    const string Prefix = "on", Key = Prefix + "e";
    void Run() {
        Resources.Load(Key);
        { const string Part = Keys.Prefix, Key = Part + "o";
          Resources.Load(Key); }
        { string Key = ReadRuntimeValue(); Resources.Load(Key); }
        Resources.Load(Key);
        { const string Key = "thr" + "ee"; Resources.Load(Key); }
    }
    void Other() { Resources.Load(Key); }
}"""
    caller = Facts.from_dict(asdict(facts("caller", source)))
    external = facts("keys", 'class Keys { public const string Other = "unused", Prefix = "tw"; }')
    index = AnalysisIndex([caller, external], catalog())

    def edges():
        result = index.analyze("caller")
        assert any(
            issue["reason"] == "dynamic_key" and issue["line"] == 8 for issue in result.unresolved
        )
        return {(edge.line, edge.key) for edge in result.edges}

    fixed = {(5, "one"), (9, "one"), (10, "three"), (12, "one")}
    assert edges() == fixed | {(7, "two")}
    assert "keys" in index.analyze("caller").dependencies
    changed = facts("keys", 'class Keys { public const string Other = "unused", Prefix = "n"; }')
    assert "caller" in index.update([changed])
    assert edges() == fixed
    assert index.analyze("caller") == AnalysisIndex([caller, changed], catalog()).analyze("caller")


def test_local_constants_do_not_invent_edges_for_early_dynamic_or_shadowed_bindings():
    caller = facts(
        "caller",
        """using UnityEngine;
class Use {
    const string Key = "one";
    void Run(string runtime) {
        { Resources.Load(Key); const string Key = "two"; }
        { const string Unknown = Read(runtime, "one"), Key = Unknown; Resources.Load(Key); }
        { const string Resources = "two"; Resources.Load("three"); }
        { const string Key = "three"; Register(Key => UnityEngine.Resources.Load(Key)); }
        Resources.Load(Key);
    }
}""",
    )
    result = AnalysisIndex([caller], catalog()).analyze("caller")
    assert [(edge.line, edge.key) for edge in result.edges] == [(9, "one")]
    assert {(issue["line"], issue["reason"]) for issue in result.unresolved} >= {
        (5, "dynamic_key"),
        (6, "dynamic_key"),
        (7, "unresolved_receiver"),
        (8, "dynamic_key"),
    }


def test_top_level_and_accessor_constants_keep_their_own_literal_bindings():
    caller = facts(
        "caller",
        """using UnityEngine;
const string Top = "one"; Resources.Load(Top);
class Use {
    object Value { get { const string Part = "tw", Key = Part + "o"; return Resources.Load(Key); } }
    object Other => Resources.Load(Top);
}""",
    )
    result = AnalysisIndex([caller], catalog()).analyze("caller")
    assert {(edge.line, edge.key) for edge in result.edges} == {(2, "one"), (4, "two")}
    assert any(
        issue["line"] == 5 and issue["reason"] == "dynamic_key" for issue in result.unresolved
    )


def test_indexer_parameters_and_accessor_values_mask_only_their_own_member():
    caller = facts(
        "caller",
        """using UnityEngine;
class Use {
    const string Seed = "two", Key = "one", value = "three";
    object this[string Key] {
        get { return Resources.Load(Key); }
        set { Resources.Load(value); Resources.Load(Use.Key); }
    }
    object this[int i, string Key] => Resources.Load(Key);
    string Prop { get => Resources.Load(value).name; init => Resources.Load(value); }
    object Each { get { foreach (string Key in Items) Resources.Load(Key); return Resources.Load(Seed); } }
    object Other => Resources.Load(Key);
    object this[Loader Resources] => Resources.Load("two");
    void Lambdas() { Register(set => Resources.Load(value)); }
}""",
    )
    result = AnalysisIndex([Facts.from_dict(asdict(caller))], catalog()).analyze("caller")
    assert {(edge.line, edge.key) for edge in result.edges} == {
        (6, "one"),
        (9, "three"),
        (10, "two"),
        (11, "one"),
        (13, "three"),
    }
    assert {issue["line"] for issue in result.unresolved if issue["reason"] == "dynamic_key"} == {
        5,
        6,
        8,
        9,
        10,
    }
    assert any(
        issue["line"] == 12 and issue["reason"] == "unresolved_receiver"
        for issue in result.unresolved
    )


def test_local_functions_bind_only_in_their_declaring_block_on_full_and_incremental_index():
    caller = facts(
        "caller",
        """using static UnityEngine.Resources;
partial class Use {
    void Other() { Load("one"); }
    void Run() {
        { Load("one"); void Load(string key) {} { Load("two"); } }
        { Load("two"); }
    }
    void Wrapped() {
        Wrap("three");
        void Wrap(string key) => UnityEngine.Resources.Load(key);
    }
}""",
    )
    sibling = facts(
        "sibling", "partial class Use { void Elsewhere() { void Load(string key) {} } }"
    )
    caller = Facts.from_dict(asdict(caller))
    incremental = AnalysisIndex([sibling], catalog())
    incremental.update([caller])
    for index in (incremental, AnalysisIndex([caller, sibling], catalog())):
        assert {(edge.key, edge.line) for edge in index.analyze("caller").edges} == {
            ("one", 3),
            ("two", 6),
            ("three", 9),
        }


def test_delegate_invocations_shadow_static_import_only_within_their_scope():
    caller = facts(
        "caller",
        """using static UnityEngine.Resources;
class Use {
    void Parameter(System.Action<string> Load) {
        Load("one");
        UnityEngine.Resources.Load("two");
    }
    void Local() {
        { System.Action<string> Load = _ => {}; Load("one"); }
        Load("three");
    }
}""",
    )
    result = AnalysisIndex([Facts.from_dict(asdict(caller))], catalog()).analyze("caller")
    assert [(edge.line, edge.key) for edge in result.edges] == [(5, "two"), (9, "three")]
    assert {(issue["line"], issue["reason"]) for issue in result.unresolved} == {
        (4, "unresolved_receiver"),
        (8, "unresolved_receiver"),
    }


@pytest.mark.parametrize(
    "inner",
    [
        'void F(System.Action<string> Load) { Load("one"); }',
        'void F(System.Action<string> Load) => Load("one");',
        '{ System.Action<string>? Load = _ => {}; Load("one"); }',
        'void F() { System.Action<string>? Load = _ => {}; Load("one"); }',
        '{ System.Action<string> other = _ => {}, Load = _ => {}; Load("one"); }',
        'for (System.Action<string> Load = null; Load != null;) { Load("one"); }',
        'for (System.Action<string> other = null, Load = other; Load != null;) Load("one");',
        'for (System.Action<string> Load = null;;) try { break; } catch (System.Exception) when (Load != null) { break; } finally { Load("one"); }',
    ],
)
def test_nested_delegate_bindings_end_before_the_outer_static_import_call(inner):
    caller = facts(
        "caller",
        f"""using static UnityEngine.Resources;
class Use {{
    void Run() {{
        Load("three");
        {inner}
        Load("two");
    }}
}}""",
    )
    result = AnalysisIndex([caller], catalog()).analyze("caller")
    assert [(edge.line, edge.key) for edge in result.edges] == [(4, "three"), (6, "two")]
    assert [(issue["line"], issue["reason"]) for issue in result.unresolved] == [
        (5, "unresolved_receiver")
    ]


def test_delegate_loop_scope_includes_nested_controls_and_all_else_branches():
    source = """using static UnityEngine.Resources;
class C {
    void M(bool run) {
        Load("three");
        for (System.Action<string> Load = null; Load != null;)
            if (run)
                while (run) Load("one");
            else
                do Load("one"); while (run);
        Load("two");
    }
}"""
    result = AnalysisIndex([facts("caller", source)], catalog()).analyze("caller")
    assert [(edge.line, edge.key) for edge in result.edges] == [(4, "three"), (10, "two")]
    assert [(issue["line"], issue["reason"]) for issue in result.unresolved] == [
        (7, "unresolved_receiver"),
        (9, "unresolved_receiver"),
    ]


@pytest.mark.parametrize("braced", [False, True])
@pytest.mark.parametrize(
    ("declaration", "expression", "key"),
    [("string Key", "Key", "one"), ("var Keys", "Keys.Key", "two")],
)
def test_foreach_shadow_ends_at_its_embedded_statement(braced, declaration, expression, key):
    statement = f"Resources.Load({expression});"
    if braced:
        statement = "{ " + statement + " }"
    caller = facts(
        "caller",
        f"""using UnityEngine;
class Keys {{ public const string Key = "two"; }}
class Use {{
    const string Key = "one";
    object Prop {{ get {{
        Resources.Load({expression});
        foreach ({declaration} in Items) {statement}
        {{ Resources.Load({expression}); }}
        return Resources.Load({expression});
    }} }}
}}""",
    )
    result = AnalysisIndex([caller], catalog()).analyze("caller")
    assert {(edge.line, edge.key) for edge in result.edges} == {(6, key), (8, key), (9, key)}
    assert [(issue["line"], issue["reason"]) for issue in result.unresolved] == [(7, "dynamic_key")]


@pytest.mark.parametrize(
    "body",
    [
        'foreach (var Resources in values) Resources.Load("one");',
        'foreach (var (Resources, other) in values) Resources.Load("one");',
        'if (value is Custom Resources && Resources.Load("one") != null) {}',
        'if (value is Custom { } Resources && Resources.Load("one") != null) {}',
        'if (value is Custom { Item: var Resources } && Resources.Load("one") != null) {}',
        'var result = value is Custom Resources ? Resources.Load("one") : null;',
        'switch (value) { case Custom Resources when Resources.Load("one") != null: break; }',
    ],
)
def test_iteration_and_pattern_receivers_are_not_bound_to_unity_types(body):
    item = facts("caller", "using UnityEngine; class Use { void Run() { " + body + " } }")
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert not result.edges
    assert any(issue["reason"] == "unresolved_receiver" for issue in result.unresolved)


@pytest.mark.parametrize(
    "body",
    [
        "foreach (var Key in values) Resources.Load(Key);",
        "foreach (var (Key, other) in values) Resources.Load(Key);",
        "if (value is string Key && Resources.Load(Key) != null) {}",
        "if (value is Custom { Item: var Key } && Resources.Load(Key) != null) {}",
        "var result = value is string Key ? Resources.Load(Key) : null;",
        "switch (value) { case string Key: Resources.Load(Key); break; }",
        "var x=new @switch { F = Key => Resources.Load(Key) };",
        "var x=new Holder { F = Key => Resources.Load(Key) };",
    ],
)
def test_iteration_and_pattern_values_do_not_resolve_shadowed_constants(body):
    item = facts(
        "caller",
        'using UnityEngine; class Use { const string Key="one"; void Run() { ' + body + " } }",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert not result.edges
    assert any(issue["reason"] == "dynamic_key" for issue in result.unresolved)


@pytest.mark.parametrize(
    "parameters", ["Key", "(Key)", "(other, Key)", "(string Key)", "(int other, string Key)"]
)
def test_lambda_parameter_shadows_constant_only_inside_its_body(parameters):
    delegate = (
        "System.Func<int, string, object>" if "," in parameters else "System.Func<string, object>"
    )
    item = facts(
        "caller",
        f"""class Use {{
const string Key="one";
{delegate} Run() {{
    UnityEngine.Resources.Load(Key);
    return {parameters} => UnityEngine.Resources.Load(Key);
}}
}}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert [(edge.key, edge.line) for edge in result.edges] == [("one", 4)]
    assert any(
        issue["reason"] == "dynamic_key" and issue["line"] == 5 for issue in result.unresolved
    )


def test_nested_lambda_receiver_and_capture_have_distinct_scopes():
    item = facts(
        "caller",
        """using UnityEngine;
class Use {
const string Key="three";
void Run() {
    Register(Resources => { Register(x => Resources.Load("one")); },
             x => Resources.Load("two"));
    Resources.Load(Key);
} }""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert {edge.key for edge in result.edges} == {"two", "three"}
    assert any(issue["reason"] == "unresolved_receiver" for issue in result.unresolved)


@pytest.mark.parametrize(
    ("parameter_type", "body"),
    [
        ("Loader", 'Resources => Resources.Load("one")'),
        ("System.Func<string, object>", 'Load => Load("one")'),
    ],
)
def test_returned_lambda_does_not_bind_a_shadowed_loader(parameter_type, body):
    item = facts(
        "caller",
        f"""using UnityEngine; using static UnityEngine.Resources;
class Loader {{ public object Load(string key) => null; }}
class Use {{ System.Func<{parameter_type}, object> Run() {{ return {body}; }} }}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert not result.edges
    assert any(issue["reason"] == "unresolved_receiver" for issue in result.unresolved)


def test_lambda_in_expression_bodied_wrapper_captures_method_parameter():
    loader = facts(
        "loader",
        "class Loader { public static System.Func<int, object> Make(string key) => x => UnityEngine.Resources.Load(key); }",
    )
    caller = facts("caller", 'class Use { void Run() { Loader.Make("one"); } }')
    assert keys(AnalysisIndex([loader, caller], catalog())) == {"one"}


def test_lambda_scope_distinguishes_relational_arguments_from_generic_type_patterns():
    item = facts(
        "caller",
        """class Use {
const string Key="one";
void Run() {
    Register(Key => a < b, c > d && UnityEngine.Resources.Load(Key) != null);
    Register(Key => value is NS.Pair<int, string> pair && UnityEngine.Resources.Load(Key) != null);
} }""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert [(edge.key, edge.line) for edge in result.edges] == [("one", 4)]
    assert any(
        issue["reason"] == "dynamic_key" and issue["line"] == 5 for issue in result.unresolved
    )


def test_conditional_and_switch_arms_preserve_lambda_scope_boundaries():
    item = facts(
        "caller",
        """class Use {
const string Key="one";
System.Func<string, object> Select(bool enabled, string value) => enabled
    ? Key => Other<int, string>.Flag ? UnityEngine.Resources.Load(Key) : UnityEngine.Resources.Load(Key)
    : value switch { Key => x => UnityEngine.Resources.Load(Key), _ => null };
}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert [(edge.key, edge.line) for edge in result.edges] == [("one", 5)]
    assert (
        sum(issue["reason"] == "dynamic_key" and issue["line"] == 4 for issue in result.unresolved)
        == 2
    )


def test_binding_uncertainty_keeps_explicit_global_loader_evidence_in_other_methods():
    item = facts(
        "caller",
        """using UnityEngine;
class Use {
void Shadowed() { foreach (var Resources in values) Resources.Load("one"); }
void Ordinary() { Resources.Load("two"); }
void Explicit() { foreach (var Resources in values) global::UnityEngine.Resources.Load("three"); }
}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert {edge.key for edge in result.edges} == {"two", "three"}
    assert any(issue["reason"] == "unresolved_receiver" for issue in result.unresolved)


def test_conditional_pattern_keeps_explicit_global_loader_evidence():
    item = facts(
        "caller",
        """class Use { void Run() {
var result = value is Custom Resources ? global::UnityEngine.Resources.Load("one") : null;
} }""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert {edge.key for edge in result.edges} == {"one"}
    assert not result.unresolved


def test_preprocessor_uses_actual_defines_preserves_lines_and_ignores_literal_directives():
    source = """using UnityEngine;
class Use {
const string Text = @"
#if FALSE
";
void Run() {
#if UNITY_EDITOR && (!SERVER || CLIENT == true)
Resources.Load("one");
#elif SERVER
Resources.Load("two");
#else
Resources.Load("three");
#endif
}
}"""
    item = facts("caller", source, context(defines=("UNITY_EDITOR", "CLIENT")))
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert {edge.key for edge in result.edges} == {"one"}
    assert result.edges[0].line == 8
    assert Facts.from_dict(asdict(item)) == item
    assert keys(
        AnalysisIndex([facts("caller", source, context(defines=("SERVER",)))], catalog())
    ) == {"two"}


@pytest.mark.parametrize(
    ("opening", "closing"),
    [
        ('$@"{string.Concat(@"nested', 'text")}"'),
        ('$$"""{{string.Concat(@"nested', 'text")}}"""'),
    ],
)
def test_nested_multiline_literals_hide_directives_without_losing_later_calls(opening, closing):
    source = f"""using UnityEngine;
class Use {{
    void Run() {{
        var text = {opening}
#if OFF
{closing};
#if OFF
        Resources.Load("one");
#endif
        Resources.Load("two");
    }}
}}"""
    result = AnalysisIndex([facts("caller", source)], catalog()).analyze("caller")
    assert [(edge.key, edge.line) for edge in result.edges] == [("two", 10)]
    assert [(issue["reason"], issue["line"]) for issue in result.unresolved] == [
        ("interpolation_expression_not_analyzed", 4)
    ]


def test_named_default_arguments_and_using_static_propagate_across_wrappers():
    loader = facts(
        "loader",
        """namespace Api { public static class Loader {
public static void Load(string suffix="one", string prefix="") { UnityEngine.Resources.Load(prefix+suffix); }
} }""",
    )
    caller = facts(
        "caller",
        """using static Api.Loader; class Use { void Run() { Load(); Load(prefix:"", suffix:"two"); } }""",
    )
    assert keys(AnalysisIndex([loader, caller], catalog())) == {"one", "two"}


def test_typed_overload_only_resolves_when_argument_type_is_supported_and_unique():
    item = facts(
        "caller",
        """class Use {
static void Load(string key) { UnityEngine.Resources.Load(key); }
static void Load(int value) { UnityEngine.Resources.Load("two"); }
void Run() { Load("one"); }
}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    # The overload body remains its own possible evidence; the call itself binds string.
    assert any(edge.key == "one" and edge.evidence.startswith("wrapper:") for edge in result.edges)
    assert not any(issue["reason"] == "ambiguous_call" for issue in result.unresolved)


def test_method_type_arguments_select_wrapper_arity_and_preserve_uncertain_overloads():
    api = facts(
        "api",
        """class Api {
        public static void Call(string key) {}
        public static void Call<T>(string key) { UnityEngine.Resources.Load(key); }
        public static void Call<T,U>(string key) {}
        public static void Pick<T>(T value, int n, string key) { UnityEngine.Resources.Load(key); }
        public static void Pick<T>(int n, T value, string key) {}
        }""",
    )
    caller = facts(
        "caller",
        """class Caller { void Run() {
        Api.Call("two");
        Api.Call<System.Collections.Generic.Dictionary<int, int>>("one");
        Api.Call<int,string>("three");
        Api.Pick(1, 1, "three");
        } }""",
    )
    api, caller = [Facts.from_dict(asdict(item)) for item in (api, caller)]
    result = AnalysisIndex([api, caller], catalog()).analyze("caller")
    assert [edge.key for edge in result.edges] == ["one"]
    assert [(issue["line"], issue["reason"]) for issue in result.unresolved] == [
        (5, "ambiguous_call")
    ]


def test_stored_constraints_can_separate_reference_and_value_overloads():
    api = facts(
        "api",
        """class Api {
        public static void Get<T>(object value) where T : class => UnityEngine.Resources.Load("one");
        public static void Get<T>(T value) where T : struct { UnityEngine.Resources.Load("two"); }
        public static void Next<T>() where T : class, new() {}
    }""",
    )
    callers = [
        facts("s", 'class S { void Run() { Api.Get<string>("x"); } }'),
        facts("i", "class I { void Run() { Api.Get<int>(1); } }"),
    ]
    restored = Facts.from_dict(asdict(api))
    assert {method.name for method in restored.methods} == {"Api.Get", "Api.Next"}
    index = AnalysisIndex([restored, *callers], catalog())
    assert keys(index, "s") == {"one"}
    assert keys(index, "i") == {"two"}


def test_unavailable_generic_inference_does_not_prove_a_competing_loader_overload():
    api = facts(
        "api",
        """class Api {
        public static void Pick(int value, string key) { UnityEngine.Resources.Load(key); }
        public static void Pick<T>(T value, string key) {}
        public static void Only<T>(T value, string key) { UnityEngine.Resources.Load(key); }
        public static void Items<T>(List<T> items, string key) { UnityEngine.Resources.Load(key); }
        }""",
    )
    caller = facts(
        "caller",
        """class Caller { void Run() {
        Api.Pick(Read(), "one");
        Api.Only(Read(), "two");
        Api.Items(Read(), "three");
        } }""",
    )
    result = AnalysisIndex([api, caller], catalog()).analyze("caller")
    assert not result.edges
    assert [(issue["line"], issue["reason"]) for issue in result.unresolved] == [
        (2, "ambiguous_call"),
        (3, "unsupported_call_binding"),
        (4, "unsupported_call_binding"),
    ]


def test_identical_inferred_signature_prefers_non_generic_wrapper():
    api = facts(
        "api",
        """class Api {
        public static void Load(string key) { UnityEngine.Resources.Load(key); }
        public static void Load<T>(T key) {}
        private static void Hidden(string key) { UnityEngine.Resources.Load(key); }
        public static void Hidden<T>(T key) {}
        }""",
    )
    caller = facts(
        "caller",
        """class Caller { void Run() {
        Api.Load("one");
        Api.Load<string>("two");
        Api.Load(Read());
        Api.Hidden("three");
        } }""",
    )
    result = AnalysisIndex([Facts.from_dict(asdict(api)), caller], catalog()).analyze("caller")
    assert [edge.key for edge in result.edges] == ["one"]
    assert [(issue["line"], issue["reason"]) for issue in result.unresolved] == [
        (4, "ambiguous_call"),
        (5, "ambiguous_call"),
    ]


def test_bare_same_type_instance_overload_uses_the_callers_implicit_receiver():
    item = facts(
        "caller",
        """class A {
        void Load(string key) { UnityEngine.Resources.Load(key); }
        void Load<T>(T key) {}
        void Go() { Load("one"); }
        static void ViaObject() { new A().Load("two"); }
        }""",
    )
    result = AnalysisIndex([Facts.from_dict(asdict(item))], catalog()).analyze("caller")
    assert [edge.key for edge in result.edges] == ["one"]
    assert any(
        issue["line"] == 5 and issue["reason"] == "unresolved_receiver"
        for issue in result.unresolved
    )


@pytest.mark.parametrize("invocation", ['Load("one")', 'A.Load("one")'])
def test_instance_tie_break_needs_an_instance_in_static_context(invocation):
    item = facts(
        "caller",
        f"""class A {{
        void Load(string key) {{ UnityEngine.Resources.Load(key); }}
        static void Load<T>(T key) {{}}
        static void Go() {{ {invocation}; }}
        }}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert not result.edges
    assert not any(issue["reason"] == "ambiguous_call" for issue in result.unresolved)


@pytest.mark.parametrize(
    "literal",
    ["2147483648", "4_294_967_295", "0x80000000", "4294967296L", "18446744073709551615UL"],
)
def test_large_integer_literals_never_bind_an_inapplicable_int_overload(literal):
    loader = facts(
        "loader",
        """class Loader {
static void Load(int value) { UnityEngine.Resources.Load("one"); }
static void Load(long value) { UnityEngine.Resources.Load("two"); }
}""",
    )
    caller = facts("caller", f"class Use {{ void Run() {{ Loader.Load({literal}); }} }}")
    result = AnalysisIndex([loader, caller], catalog()).analyze("caller")
    assert "one" not in {edge.key for edge in result.edges}
    assert result.edges or any(
        issue["reason"] == "unsupported_call_binding" for issue in result.unresolved
    )


def test_same_type_name_in_unreferenced_assembly_cannot_shadow_visible_symbol():
    good = facts(
        "good", 'public class Keys { public const string Value="one"; }', context("Visible")
    )
    other = facts(
        "other", 'public class Keys { public const string Value="two"; }', context("Hidden")
    )
    caller = facts(
        "caller",
        "class Use { void Run() { UnityEngine.Resources.Load(Keys.Value); } }",
        context("Game", references=("Visible",)),
    )
    index = AnalysisIndex([good, other, caller], catalog())
    assert keys(index) == {"one"}
    assert "good" in index.analyze("caller").dependencies
    updated = facts(
        "caller",
        "class Use { void Run() { UnityEngine.Resources.Load(Keys.Value); } }",
        context("Game", references=("Hidden",)),
    )
    assert "caller" in index.update([updated])
    assert keys(index) == {"two"}


@pytest.mark.parametrize(
    ("part_source", "assembly", "shadowed"),
    [
        ("namespace N; partial class Use<T> { MyLoader Resources; }", "Game", True),
        ("namespace N; partial class Use<T> { MyLoader Resources { get; } }", "Game", True),
        ("namespace N; partial class Use<T> { MyLoader Resources; }", "Library", False),
        ("namespace Other; partial class Use<T> { MyLoader Resources; }", "Game", False),
        ("namespace N; partial class Other<T> { MyLoader Resources; }", "Game", False),
        ("namespace N; partial class Use { MyLoader Resources; }", "Game", False),
        ("namespace N; file partial class Use<T> { MyLoader Resources; }", "Game", False),
        ("namespace N; partial class Use<T> { void F(MyLoader Resources) {} }", "Game", False),
        ("namespace N; partial class Use<T> { void F() { MyLoader Resources; } }", "Game", False),
        (
            "namespace N; partial class Use<T> { bool Active => Value is MyLoader Resources; }",
            "Game",
            False,
        ),
        (
            "namespace N; partial class Use<T> { int P { get { MyLoader Resources; return 0; } } }",
            "Game",
            False,
        ),
    ],
)
def test_partial_receiver_requires_a_member_of_the_same_assembly_and_type(
    part_source, assembly, shadowed
):
    caller = facts(
        "caller",
        """using UnityEngine; namespace N; partial class Use<T> { void Run() {
            Resources.Load("one");
            global::UnityEngine.Resources.Load("two");
        } }""",
        context("Game", references=("Library",)),
    )
    part = Facts.from_dict(asdict(facts("part", part_source, context(assembly))))
    index = AnalysisIndex([caller, part], catalog())
    result = index.analyze("caller")
    assert keys(index) == ({"two"} if shadowed else {"one", "two"})
    assert ("part" in result.dependencies) is shadowed
    assert any(issue["reason"] == "unresolved_receiver" for issue in result.unresolved) is shadowed


def test_new_global_type_shadow_invalidates_an_imported_constant_binding():
    imported = facts("keys", 'namespace N { class Keys { public const string Value="one"; } }')
    caller = facts(
        "caller", "using N; class Use { void Run() { UnityEngine.Resources.Load(Keys.Value); } }"
    )
    shadow = facts("shadow", 'class Keys { public static readonly string Value="two"; }')
    index = AnalysisIndex([imported, caller], catalog())
    assert keys(index) == {"one"}
    assert "caller" in index.update([shadow])
    assert index.analyze("caller") == AnalysisIndex([imported, caller, shadow], catalog()).analyze(
        "caller"
    )
    assert not keys(index)
    assert "caller" in index.update([], removed=["shadow"])
    assert keys(index) == {"one"}


def test_inherited_receiver_uses_partial_base_assembly_and_generic_arity():
    caller = facts(
        "caller",
        """using UnityEngine; partial class Use {
        void Go() { Resources.Load("one"); global::UnityEngine.Resources.Load("two"); }
    }""",
        context("Game", references=("Library",)),
    )
    base_part = facts(
        "part", "partial class Use : Bridge { }", context("Game", references=("Library",))
    )
    bridge = facts(
        "bridge",
        "using Lib; class Bridge : Root<int> { }",
        context("Game", references=("Library",)),
    )
    library = """namespace Lib {
        public class Root { protected Provider Resources; }
        public class Root<T> { ACCESS Provider Resources { get; } }
    }"""
    index = AnalysisIndex([caller, base_part, bridge], catalog())
    assert keys(index) == {"two"}  # Unavailable base leaves the short receiver uncertain.
    for access, expected in [("internal", {"one", "two"}), ("protected", {"two"})]:
        changed = Facts.from_dict(
            asdict(facts("lib", library.replace("ACCESS", access), context("Library")))
        )
        assert "caller" in index.update([changed])
        assert keys(index) == expected
        assert index.analyze("caller") == AnalysisIndex(
            [caller, base_part, bridge, changed], catalog()
        ).analyze("caller")
    assert "caller" in index.update([], removed=["part"])
    assert keys(index) == {"one", "two"}


def test_inherited_calls_and_constant_keys_precede_static_imports_and_rebind():
    caller = facts(
        "caller",
        """using static UnityEngine.Resources;
        using static Keys;
        class Caller : Middle { void Run() {
            Load("two");
            global::UnityEngine.Resources.Load(K);
        } }
        class Middle : Base {}
        class Keys { public const string K = "three"; }""",
    )
    noop = facts(
        "base", 'class Base { protected void Load(string k) {} protected const string K = "one"; }'
    )
    wrapper = facts(
        "base",
        """class Base { protected void Load(string k) { UnityEngine.Resources.Load(k); }
        private const string K = "one"; }""",
    )
    index = AnalysisIndex([caller, noop], catalog())
    assert keys(index) == {"one"}
    assert "base" in index.dependencies["caller"]
    assert "caller" in index.update([wrapper])
    assert keys(index) == {"two", "three"}
    assert "caller" in index.update([], removed=["base"])
    result = index.analyze("caller")
    assert not result.edges
    assert {issue["reason"] for issue in result.unresolved} == {
        "dynamic_key",
        "unresolved_receiver",
    }


def test_unity_base_allows_alias_and_project_wrapper_but_keeps_data_member_shadowing():
    caller = facts(
        "caller",
        """using UnityEngine;
        using R = UnityEngine.Resources;
        using gameObject = UnityEngine.Resources;
        class Use : MonoBehaviour {
            void Go() { R.Load("one"); Assets.Load("two"); gameObject.Load("three"); }
        }
        static class Extensions { public static void Load(this GameObject value, string key) {} }
    """,
    )
    wrapper = facts(
        "wrapper",
        """class Assets {
        public static void Load(string key) { UnityEngine.Resources.Load(key); }
    }""",
    )
    index = AnalysisIndex([caller, wrapper], catalog())
    assert keys(index) == {"one", "two"}
    assert [(issue["call"], issue["reason"]) for issue in index.analyze("caller").unresolved] == [
        ("gameObject.Load", "unresolved_receiver")
    ]


def test_nested_class_rebinds_when_an_enclosing_inherited_static_receiver_changes():
    caller = Facts.from_dict(
        asdict(
            facts(
                "caller",
                """using UnityEngine;
        class Outer : Base {
            class Inner { void Go() { Resources.Load("one"); UnityEngine.Resources.Load("two"); } }
            class Own {
                class Resources { public static void Load(string k) { UnityEngine.Resources.Load("three"); } }
                void Go() { Resources.Load("one"); }
            }
        }""",
            )
        )
    )
    clean = facts("base", "class Base {}")
    hidden = facts(
        "base",
        """class Base { protected static Provider Resources; }
        class Provider { public void Load(string key) {} }""",
    )
    index = AnalysisIndex([caller, hidden], catalog())

    def calls():
        return {(edge.line, edge.key) for edge in index.analyze("caller").edges}

    baseline = calls()
    assert (3, "one") not in baseline and (3, "two") in baseline and (6, "three") in baseline
    assert "caller" in index.update([clean])
    assert calls() == baseline | {(3, "one")}
    assert "caller" in index.update([hidden])
    assert calls() == baseline


def test_inherited_first_identifier_masks_a_qualified_loader_but_global_bypasses_it():
    caller = facts(
        "caller",
        """class Use : Base {
        void Go() { UnityEngine.Resources.Load("one"); global::UnityEngine.Resources.Load("two"); }
    }""",
    )
    clean = facts("base", "class Base {}")
    shadow = facts(
        "base",
        """class Base { protected P UnityEngine; }
        class P { public Provider Resources; }
        class Provider { public void Load(string key) {} }""",
    )
    index = AnalysisIndex([caller, shadow], catalog())
    assert keys(index) == {"two"}
    assert "caller" in index.update([clean]) and keys(index) == {"one", "two"}
    assert "caller" in index.update([shadow]) and keys(index) == {"two"}


@pytest.mark.parametrize(
    ("base", "members", "expected"),
    [
        ("MonoBehaviour", "", {"one", "two"}),
        ("UnknownBase", "", {"two"}),
        (
            "Base",
            "class Base { protected class Resources { public static void Load(string k) {} } }",
            {"two"},
        ),
    ],
)
def test_inherited_short_loader_preserves_known_bases_and_explicit_controls(
    base, members, expected
):
    caller = facts(
        "caller",
        f"""using UnityEngine;
        class Use : {base} {{ void Run() {{ Resources.Load("one"); global::UnityEngine.Resources.Load("two"); }} }}
        {members}""",
    )
    assert keys(AnalysisIndex([caller], catalog())) == expected


@pytest.mark.parametrize(("type_", "value"), [("int", "32"), ("string", '"ignored"')])
def test_partial_constant_receiver_rebinds_without_hiding_string_key_constants(type_, value):
    caller = facts(
        "caller",
        """using UnityEngine; partial class A {
            const string Key = "two";
            void Run() { Resources.Load("one"); global::UnityEngine.Resources.Load(Key); }
        }""",
        context("Game", references=("Library",)),
    )
    source = (
        f"partial class A {{ const {type_} Resources = {value}; }} "
        f"static class Extensions {{ public static object Load(this {type_} x, string p) => null; }}"
    )
    foreign = facts("foreign", source, context("Library"))
    other_arity = facts("generic", f"partial class A<T> {{ const {type_} Resources = {value}; }}")
    member = Facts.from_dict(asdict(facts("member", source, context("Game"))))
    initial = [caller, foreign, other_arity]
    index = AnalysisIndex(initial, catalog())
    assert keys(index) == {"one", "two"}
    assert "caller" in index.update([member])
    assert index.analyze("caller") == AnalysisIndex([*initial, member], catalog()).analyze("caller")
    assert keys(index) == {"two"}
    assert "caller" in index.update([], removed=["member"])
    assert keys(index) == {"one", "two"}


@pytest.mark.parametrize(
    ("literal", "expected"),
    [
        ("-2147483648", "one"),
        ("-0x80000000", "one"),
        ("-0b" + "1" + "0" * 31, "one"),
        ("-0x80000000U", "two"),
        ("-0x8000000000000000", "two"),
        ("-0x8000000000000000L", "two"),
        ("-0b" + "1" + "0" * 63, "two"),
        ("-0b" + "1" + "0" * 63 + "L", "two"),
    ],
)
def test_signed_minimum_literals_keep_type_for_each_radix(literal, expected):
    loader = facts(
        "loader",
        """class Loader {
public static void Load(int value) { UnityEngine.Resources.Load("one"); }
public static void Load(long value) { UnityEngine.Resources.Load("two"); }
}""",
    )
    caller = facts("caller", f"class Use {{ void Run() {{ Loader.Load({literal}); }} }}")
    assert keys(AnalysisIndex([loader, caller], catalog())) == {expected}


def test_compilation_metadata_is_shared_per_index_and_released_after_last_owner():
    import json

    build = context("Game", references=tuple(f"Dependency{i}" for i in range(100)))
    items = [
        Facts.from_dict(json.loads(json.dumps(asdict(facts(str(i), f"class C{i} {{ }}", build)))))
        for i in range(32)
    ]
    index = AnalysisIndex(items, catalog())
    assert len({id(item.build) for item in index.facts.values()}) == 1
    assert len(index._contexts) == 1
    index.update([], removed=[str(i) for i in range(32)])
    assert not index._contexts and not index._visibility


def test_global_qualification_and_nearer_type_take_precedence_over_alias():
    item = facts(
        "caller",
        """using Loader = UnityEngine.Resources;
class Use {
class Loader { public static void Load(string value) {} }
void Run() { Loader.Load("two"); global::UnityEngine.Resources.Load("one"); }
}""",
    )
    assert keys(AnalysisIndex([item], catalog())) == {"one"}


def test_inactive_assembly_and_unknown_preprocessor_context_remain_explicit():
    inactive = facts(
        "caller",
        'class Use { void Run() { UnityEngine.Resources.Load("one"); } }',
        {
            "state": "not_in_compilation",
            "revision": "build-one",
            "target": "Linux",
            "assemblies_type": "Editor",
        },
    )
    result = AnalysisIndex([inactive], catalog()).analyze("caller")
    assert not result.edges
    assert any(issue["reason"] == "inactive_build_context" for issue in result.unresolved)
    unknown = parse_csharp(
        "caller",
        "Assets/Caller.cs",
        '#if PLATFORM\nclass Use { void Run() { UnityEngine.Resources.Load("one"); } }\n#endif',
    )
    result = AnalysisIndex([unknown], catalog()).analyze("caller")
    assert any(issue["reason"] == "build_context_unavailable" for issue in result.unresolved)


def test_relative_alias_and_global_alias_bypass_resolve_different_symbols():
    item = facts(
        "caller",
        """
class Keys { public const string Value="one"; }
namespace A {
using Selected = Keys;
class Keys { public const string Value="two"; }
class Use { void Run() {
UnityEngine.Resources.Load(Selected.Value);
UnityEngine.Resources.Load(global::Keys.Value);
} } }""",
    )
    assert keys(AnalysisIndex([item], catalog())) == {"one", "two"}


@pytest.mark.parametrize("directive, call", [("Util", "Assets.Get"), ("static Util.Assets", "Get")])
def test_nested_namespace_uses_imports_from_their_declaring_scope(directive, call):
    caller = facts(
        "caller",
        f"""using global::Util;
        namespace App {{ using {directive};
            namespace Child {{
                class Use {{ void Go() {{ {call}("one"); }} }}
            }}
        }}""",
    )
    wrappers = facts(
        "wrappers",
        """
        namespace Util { public static class Assets {
            public static void Get(string k) { UnityEngine.Resources.Load("two"); } } }
        namespace App.Util { public static class Assets {
            public static void Get(string k) { UnityEngine.Resources.Load(k); } } }
        namespace App.Child.Util { public static class Assets {
            public static void Get(string k) { UnityEngine.Resources.Load("three"); } } }
    """,
    )
    assert keys(AnalysisIndex([Facts.from_dict(asdict(caller)), wrappers], catalog())) == {"one"}


def test_relative_namespace_alias_and_static_prefix_namespace_are_not_conflated():
    item = facts(
        "caller",
        """
namespace staticApi { class Keys { public const string Value="one"; } }
namespace A.Inner { class Keys { public const string Value="two"; } }
namespace A { using Selected = Inner; using staticApi;
class Use { void Run() { UnityEngine.Resources.Load(Selected.Keys.Value); UnityEngine.Resources.Load(Keys.Value); } }
}""",
    )
    assert keys(AnalysisIndex([item], catalog())) == {"one", "two"}


@pytest.mark.parametrize(
    ("directive", "library"),
    [
        ("using Base = global::GlobalLib;", "namespace GlobalLib.Util { class Helper { BODY } }"),
        (
            "using GlobalLib;",
            "namespace GlobalLib { class Base { public class Util { public class Helper { BODY } } } }",
        ),
    ],
)
def test_import_directive_uses_enclosing_alias_or_imported_type_before_global(directive, library):
    caller = facts(
        "caller",
        f"""namespace Company {{ {directive} namespace Game {{
        using API = Base.Util;
        class Use {{ void Go() {{ API.Helper.Get("one"); }} }}
    }} }}""",
    )
    body = "public static void Get(string value) { UnityEngine.Resources.Load(VALUE); }"
    good = facts("good", library.replace("BODY", body.replace("VALUE", "value")))
    global_type = facts(
        "global",
        "namespace Base.Util { class Helper { BODY } }".replace(
            "BODY", body.replace("VALUE", '"two"')
        ),
    )
    nearer = facts(
        "nearer",
        "namespace Company.Game.Base.Util { class Helper { BODY } }".replace(
            "BODY", body.replace("VALUE", '"three"')
        ),
    )
    initial = [caller, good, global_type]
    index = AnalysisIndex(initial, catalog())
    assert keys(index) == {"one"}
    assert "caller" in index.update([nearer])
    assert keys(index) == {"three"}
    assert index.analyze("caller") == AnalysisIndex([*initial, nearer], catalog()).analyze("caller")
    assert "caller" in index.update([], removed=["nearer"])
    assert keys(index) == {"one"}


def test_defaults_resolve_in_declaring_assembly_and_invalidate_callers():
    loader = facts(
        "loader",
        """class Loader {
public const string Key="one";
public static void Load(string value=Key) { UnityEngine.Resources.Load(value); }
}""",
        context("Library"),
    )
    caller = facts(
        "caller", "class Use { void Run() { Loader.Load(); } }", context("Game", ("Library",))
    )
    index = AnalysisIndex([loader, caller], catalog())
    assert keys(index) == {"one"}
    changed = facts(
        "loader",
        """class Loader {
public const string Key="two";
public static void Load(string value=Key) { UnityEngine.Resources.Load(value); }
}""",
        context("Library"),
    )
    assert "caller" in index.update([changed])
    assert keys(index) == {"two"}


def test_known_and_unknown_parameter_types_do_not_guess_overloads():
    item = facts(
        "caller",
        """class Use {
static void Load(string key) { UnityEngine.Resources.Load(key); }
static void Load(int value) { }
void Run(object value) { Load(value); Load(missing:"one"); }
}""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert not result.edges
    assert any(issue["reason"] == "unsupported_call_binding" for issue in result.unresolved)


def test_named_native_loader_key_can_follow_other_arguments():
    item = facts(
        "caller",
        """class Use { void Run() {
UnityEngine.Resources.Load(systemTypeInstance: typeof(object), path:"one");
UnityEngine.AddressableAssets.Addressables.LoadAssetAsync<object>(key:"missing");
} }""",
    )
    result = AnalysisIndex([item], catalog()).analyze("caller")
    assert {edge.key for edge in result.edges} == {"one"}
    assert any(issue.get("key") == "missing" for issue in result.unresolved)


@pytest.mark.parametrize("expression", ["A &&", "(A", "A B", "A | B", "A ==", "!", "A)"])
def test_invalid_preprocessor_conditions_are_rejected(expression):
    with pytest.raises(ValueError):
        facts("caller", f"#if {expression}\nclass C {{}}\n#endif")


def test_nested_inactive_source_and_file_defines_do_not_leak_references():
    item = facts(
        "caller",
        """#define LOCAL
#if ABSENT
"unclosed ignored text
#if LOCAL
class Invalid { }
#endif
#else
class Use { void Run() {
#if LOCAL && (!ABSENT == true) // trailing comment
UnityEngine.Resources.Load("one");
#endif
} }
#endif""",
    )
    assert keys(AnalysisIndex([item], catalog())) == {"one"}


@pytest.mark.parametrize("name", ["System.String", "@string"])
def test_shadowed_type_spelling_never_proves_builtin_reference_constraint(name):
    declaration = (
        "namespace System { public struct String {} }"
        if name == "System.String"
        else "public struct @string {}"
    )
    src = f"""namespace Game {{ {declaration}
      class Api {{
        public static void Get<T>(object value) where T:class {{UnityEngine.Resources.Load("one");}}
        public static void Get<T>(T value) where T:struct {{UnityEngine.Resources.Load("two");}}
      }}
      class Use {{ void Run({name} value) {{ Api.Get<{name}>(value); }} }}
    }}"""
    # Put methods and the caller in separate facts so wrapper bodies are not direct caller edges.
    library, caller = src.split("class Use")
    index = AnalysisIndex(
        [facts("api", library + "}"), facts("caller", "namespace Game { class Use" + caller)],
        catalog(),
    )
    assert "one" not in keys(index)


def test_same_short_type_name_across_namespaces_does_not_prove_overload():
    api = facts(
        "api",
        """namespace A { public class Widget {} public class Api {
    public static void Get(Widget w) {UnityEngine.Resources.Load("one");}
    public static void Get(object w) {UnityEngine.Resources.Load("two");} } }""",
    )
    caller = facts(
        "caller",
        "namespace B { public class Widget {} class Use { void Run(Widget w) { A.Api.Get(w); } } }",
    )
    assert "one" not in keys(AnalysisIndex([api, caller], catalog()))


def test_inherited_field_changes_refresh_unqualified_wrapper_only():
    api = facts(
        "api",
        "class Api {public static void Fetch(string s){UnityEngine.Resources.Load(s);}} class Provider {public void Fetch(string s) {}}",
    )
    mid = facts("mid", "class Mid : Parent {}")
    clear = facts("base", "class Parent {}")
    shadow = facts("base", "class Parent { protected Provider Api; }")
    caller = facts(
        "caller", 'class Derived : Mid {void Run(){Api.Fetch("one");global::Api.Fetch("three");}}'
    )
    index = AnalysisIndex([api, mid, clear, caller], catalog())
    assert keys(index) == {"one", "three"}
    for change, expected in ((shadow, {"three"}), (clear, {"one", "three"})):
        assert "caller" in index.update([change])
        assert keys(index) == keys(AnalysisIndex([api, mid, change, caller], catalog())) == expected


@pytest.mark.parametrize(
    "spelling,prefix",
    [
        ("System.String", ""),
        ("String", "using System;"),
        ("S", "using S = global::System.String;"),
        ("Framework.String", "using Framework = global::System;"),
        ("Framework::String", "using Framework = global::System;"),
    ],
)
def test_framework_signatures_bind_at_the_declaration(spelling, prefix):
    helper = facts(
        "helper",
        prefix
        + " public static class Api { public static void Get("
        + spelling
        + " p) { UnityEngine.Resources.Load(p); } }",
    )
    caller = facts("caller", 'using S = Other; class Use { void Run() { Api.Get("one"); } }')
    assert keys(AnalysisIndex([helper, caller], catalog())) == {"one"}


@pytest.mark.parametrize("receiver", ["", "A."])
def test_static_context_excludes_an_exact_instance_signature(receiver):
    caller = facts(
        "caller",
        "class A { void Get(string p) { UnityEngine.Resources.Load(p); } static void Get(object p) {} static void Run() { "
        + receiver
        + 'Get("one"); } }',
    )
    assert not keys(AnalysisIndex([caller], catalog()))


@pytest.mark.parametrize(
    "body",
    [
        "void Run(){void Local(){this.Get(1);}Local();}",
        "int Value {get {return Get(1);}}",
        "int Value => Get(1);",
        "void Run(){System.Func<int> f = () => Get(1);}",
    ],
)
def test_instance_overload_in_lexical_receiver_and_partial_class(body):
    first = facts(
        "helper",
        'partial class A {private int Get(int n){UnityEngine.Resources.Load("one");return n;} private static int Get(object n){return 0;} }',
    )
    caller = facts("caller", "partial class A {" + body + "}")
    assert keys(AnalysisIndex([first, caller], catalog())) == {"one"}


@pytest.mark.parametrize(
    "body",
    [
        "void Run(){static void Local(){Get(1);}Local();}",
        "static int Value {get {return Get(1);}}",
        "static int Value => Get(1);",
        "void Run(){System.Func<int> f = static () => Get(1);}",
    ],
)
def test_static_context_within_lexical_receiver_excludes_instance_overload(body):
    first = facts(
        "helper",
        'partial class A {private int Get(int n){UnityEngine.Resources.Load("one");return n;} private static int Get(object n){return 0;} }',
    )
    caller = facts("caller", "partial class A {" + body + "}")
    assert not keys(AnalysisIndex([first, caller], catalog()))


@pytest.mark.parametrize(
    "spelling", ["string", "System.String", "global::System.String", "F::String"]
)
@pytest.mark.parametrize("overload", ["object", "generic"])
def test_aliases_preserve_identity_conversion_and_nongeneric_tie(spelling, overload):
    other = (
        "public static void Get(object p) {}"
        if overload == "object"
        else "public static void Get<T>(T p) {}"
    )
    api = facts(
        "api",
        "using F = global::System; class Api {public static void Get("
        + spelling
        + " p) {UnityEngine.Resources.Load(p);} "
        + other
        + "}",
    )
    caller = facts(
        "caller",
        "using F = global::System; class Use {void Forward("
        + spelling
        + ' value){Api.Get(value);} void Run(){Forward("one");}}',
    )
    assert keys(AnalysisIndex([api, caller], catalog())) == {"one"}


def test_partial_declarations_in_the_consuming_assembly_hide_referenced_homonyms():
    game = context("Game", ["Lib"])
    consumer = facts("caller", "partial class A {static int Value => Get(1);}", game)
    local = facts(
        "local",
        'partial class A {private static int Get(object n){UnityEngine.Resources.Load("one");return 0;}}',
        game,
    )
    foreign = facts(
        "other",
        'public partial class A {public static int Get(int n){UnityEngine.Resources.Load("two");return 0;}}',
        context("Lib"),
    )
    index = AnalysisIndex([consumer, local], catalog())
    assert keys(index) == {"one"}
    index.update([foreign])
    assert keys(index) == keys(AnalysisIndex([foreign, local, consumer], catalog())) == {"one"}


@pytest.mark.parametrize("receiver", ["", "this."])
def test_inherited_instance_overload_has_identical_implicit_and_explicit_receivers(receiver):
    api = facts(
        "api",
        'public class A {public int Get(int n){UnityEngine.Resources.Load("one");return 1;} public static int Get(object n){UnityEngine.Resources.Load("two");return 2;}}',
    )
    consumer = facts("caller", "class B : A {int Value => " + receiver + "Get(1);}")
    assert keys(AnalysisIndex([api, consumer], catalog())) == {"one"}


@pytest.mark.parametrize("receiver", ["", "this."])
def test_foreign_member_cannot_hide_inherited_local_method(receiver):
    game = context("Game", ["Lib"])
    parent = facts(
        "parent",
        'public class Parent {public int Get(int n){UnityEngine.Resources.Load("one");return n;}}',
        game,
    )
    declaration = facts("partial", "public partial class A : Parent {}", game)
    caller = facts("caller", "public partial class A { int Value => " + receiver + "Get(1);}", game)
    foreign = facts(
        "other",
        'public class A {public static int Get(int n){UnityEngine.Resources.Load("two");return n;}}',
        context("Lib"),
    )
    index = AnalysisIndex([caller, declaration, parent], catalog())
    assert keys(index) == {"one"}
    index.update([foreign])
    assert (
        keys(index)
        == keys(AnalysisIndex([caller, declaration, parent, foreign], catalog()))
        == {"one"}
    )
