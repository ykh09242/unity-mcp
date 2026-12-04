"""Field contracts shared by graph configuration admission, storage and transfer."""


class InvalidGraphRequest(ValueError):
    """The caller can correct the action or its options without reconnecting."""


CONFIG_FIELDS = {
    "rule": {"call", "argument", "scheme", "mode", "prefix", "suffix", "enabled"},
    "source": {"root", "include", "exclude", "mappings", "git_revision", "adapter"},
    "policy": {"exclude", "respect_gitignore"},
}
MAPPING_FIELDS = {"field", "scheme", "mode", "prefix", "suffix", "values"}
ADAPTER_FIELDS = {"name", "version"}


def require_fields(kind, value):
    if kind not in CONFIG_FIELDS or not isinstance(value, dict):
        raise InvalidGraphRequest("Configuration kind must be rule, source or policy")
    if value.keys() - CONFIG_FIELDS[kind]:
        raise InvalidGraphRequest("Configuration contains unsupported fields")
    if kind == "source":
        adapter = value.get("adapter", {})
        mappings = value.get("mappings", [])
        if (
            not isinstance(adapter, dict)
            or adapter.keys() - ADAPTER_FIELDS
            or not isinstance(mappings, list)
        ):
            raise InvalidGraphRequest("Unsupported source adapter or mappings")
        if any(not isinstance(item, dict) or item.keys() - MAPPING_FIELDS for item in mappings):
            raise InvalidGraphRequest("Configuration contains unsupported mapping fields")
    return value


def invalid_fields_sql(kind, field):
    """Same allowlists in SQLite, including when an older writer has the DB open."""

    def unknown(value, permitted):
        names = ",".join(f"'{key}'" for key in sorted(permitted))
        return f"EXISTS (SELECT 1 FROM json_each({value}) WHERE key NOT IN ({names}))"

    checks = [f"json_type({field})<>'object'", unknown(field, CONFIG_FIELDS[kind])]
    if kind == "source":
        checks += [
            f"json_type({field},'$.adapter') NOT IN ('object')",
            f"json_type({field},'$.mappings') NOT IN ('array')",
            unknown(
                f"CASE WHEN json_type({field},'$.adapter')='object' THEN json_extract({field},'$.adapter') ELSE '{{}}' END",
                ADAPTER_FIELDS,
            ),
            f"EXISTS (SELECT 1 FROM json_each({field},'$.mappings') m WHERE m.type<>'object' OR "
            + unknown("CASE WHEN m.type='object' THEN m.value ELSE '{}' END", MAPPING_FIELDS)
            + ")",
        ]
    return "(CASE WHEN json_valid(" + field + ") THEN (" + " OR ".join(checks) + ") ELSE 1 END)"
