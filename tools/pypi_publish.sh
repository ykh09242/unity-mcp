#!/usr/bin/env bash

# Build and upload the Python package to PyPI (manual).
#
# Requirements:
# - Python 3.11 or later available on PATH as python3.
# - `uv` installed (used to build the sdist and wheel).
# - `twine` installed (used to upload to PyPI / TestPyPI).
# - Credentials provided via environment variables:
#   - Preferred: PYPI_TOKEN (a PyPI API token)
#   - Or: TWINE_USERNAME and TWINE_PASSWORD
#
# Usage:
#   export PYPI_TOKEN="pypi-..."
#   ./tools/pypi_publish.sh
#
# TestPyPI:
#   ./tools/pypi_publish.sh --test
#
# Notes:
# - PyPI does not allow overwriting an existing version; bump the version in Server/pyproject.toml first.
# - This script clears Server/dist/*.whl and Server/dist/*.tar.gz before building.
# - Only artifacts matching the name and exact version in Server/pyproject.toml are uploaded.

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && (pwd -W 2>/dev/null || pwd))"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && (pwd -W 2>/dev/null || pwd))"

REPOSITORY="pypi"

if (( $# > 1 )) || { (( $# == 1 )) && [[ "$1" != "--test" ]]; }; then
  echo "Usage: $(basename "$0") [--test]" >&2
  echo "Environment:" >&2
  echo "  PYPI_TOKEN (preferred) or TWINE_USERNAME/TWINE_PASSWORD" >&2
  exit 2
fi

if (( $# == 1 )); then
  REPOSITORY="testpypi"
fi

if [[ "${PYPI_TOKEN:-}" != "" && "${TWINE_PASSWORD:-}" == "" ]]; then
  export TWINE_USERNAME="__token__"
  export TWINE_PASSWORD="$PYPI_TOKEN"
fi

if [[ "${TWINE_USERNAME:-}" == "" || "${TWINE_PASSWORD:-}" == "" ]]; then
  echo "Error: missing credentials. Set PYPI_TOKEN or TWINE_USERNAME and TWINE_PASSWORD." >&2
  exit 2
fi

if ! command -v uv >/dev/null 2>&1; then
  echo "Error: uv is not installed. Install it and retry." >&2
  exit 2
fi

# -P keeps the current directory off the module search path, so a `twine` folder there cannot
# run with the upload credentials. The option exists from Python 3.11.
python3 -c 'import sys; raise SystemExit(sys.version_info < (3, 11))' >/dev/null 2>&1 || {
  echo "Error: python3 must be Python 3.11 or later." >&2
  exit 2
}

python3 -P -m twine --version >/dev/null 2>&1 || {
  echo "Error: twine is not installed. Install it (e.g. python3 -m pip install --upgrade twine) and retry." >&2
  exit 2
}

(
  cd "$ROOT_DIR/Server"
  mkdir -p dist
  rm -f dist/*.whl dist/*.tar.gz
  uv build
)

DIST_DIR="$ROOT_DIR/Server/dist"
if [[ ! -d "$DIST_DIR" ]]; then
  echo "Error: dist dir not found: $DIST_DIR" >&2
  exit 2
fi

ARTIFACT_NAMES="$(python3 "$SCRIPT_DIR/python_distribution_files.py" "$ROOT_DIR/Server/pyproject.toml" "$DIST_DIR")"
FILES=()
while IFS= read -r filename; do
  [[ -n "$filename" ]] && FILES+=("$DIST_DIR/$filename")
done <<< "$ARTIFACT_NAMES"

if (( ${#FILES[@]} == 0 )); then
  echo "Error: no files found in $DIST_DIR" >&2
  exit 2
fi

python3 -P -m twine upload --repository "$REPOSITORY" "${FILES[@]}"
