"""Validate repeated CLI options before their keys are collapsed into a dictionary."""

from collections.abc import Container

import click


def reject_repeated_key(key: str, keys: Container[str], option: str) -> None:
    if key in keys:
        raise click.BadParameter(f"Repeated key {key!r}.", param_hint=option)
