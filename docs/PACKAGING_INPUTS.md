# Packaging input pins

The Docker image and MCPB generator retain these reviewed top-level inputs:

| Input | Pin | Evidence |
| --- | --- | --- |
| Python base image | `python:3.14-slim@sha256:6d1ef73b35eb9aa9e2e268517bc82e2e8ec7a74dbac397b46c70b020331084d0` | Official Docker Hub tag metadata matched the byte-hashed OCI index on 2026-12-26. |
| Docker uv installer | `uv==0.14.0` | The Docker build and CI use the same PyPI release. |
| MCPB executable | `@anthropic-ai/mcpb@2.1.2` | Exact npm release metadata and the upstream CLI supported `pack [directory] [output]` on 2026-11-04. |

The Python digest selects a multiarchitecture OCI index, preserving platform
selection. Its Linux amd64 child digest is
`sha256:8548aabd3961a19911cca28aabb3791b9301a018a99af27e5105b49db1b15b12`.
Its Linux arm64/v8 child is
`sha256:078a9749779e596fb8de1df43eec3501f730393f537766141fddf557b376d179`.
Both child manifests and configuration digests were byte-hashed and declare Python
3.14.11. This verifies registry metadata. Docker execution remains unverified.
The server's Python dependencies are declared separately in `Server/pyproject.toml`.

Sources: [official Python tag metadata](https://hub.docker.com/v2/repositories/library/python/tags/3.14-slim),
[official Python Dockerfile](https://github.com/docker-library/python/blob/9992a90f27bad0eb30bbcacb184aecd202fcb699/3.14/slim-trixie/Dockerfile),
[uv 0.14.0 release metadata](https://pypi.org/pypi/uv/0.14.0/json),
[uv Docker guidance](https://docs.astral.sh/uv/guides/integration/docker/),
[MCPB 2.1.2 metadata](https://registry.npmjs.org/@anthropic-ai%2fmcpb/2.1.2),
and [MCPB CLI at the release commit](https://github.com/anthropics/mcpb/blob/2a788100a60db19a6b1c018fb1cf84ae85de9537/src/cli/cli.ts).

`generate_mcpb.py` uses `npx --yes` with the exact MCPB version, avoiding a
floating package selection or interactive installation prompt. The existing
Windows command-shim handling, staging and atomic final replacement are retained.
On Windows, uv 0.13.10 built the server wheel and source distribution. The
earlier MCPB 2.1.2 bundle check used Node 26.13.0. Docker base verification covers the registry index and platform digests.

The Docker build passes `--compile-bytecode` to `uv sync` to move dependency
compilation into the image build. For a preinstalled stdio server with a tight
initialization deadline, `uv pip install --compile-bytecode <wheel>` applies the
same option at installation. A fresh Windows Python 3.15 wheel installation with
this option completed its first stdio initialization within the 10-second probe
deadline. [uv bytecode guidance](https://docs.astral.sh/uv/guides/integration/docker/#compiling-bytecode)

These pins prevent top-level drift, but do not promise reproducible artifact bytes.
The Dockerfile still consumes apt repositories and unpinned apt package versions;
MCPB's transitive npm dependencies retain upstream ranges. Registries must remain
available. Upgrade pins deliberately, recheck official metadata and CLI contracts,
run packaging regression tests, and keep these dates and validation limits current.
