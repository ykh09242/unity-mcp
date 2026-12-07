# Dependency refresh for December 7, 2026

| Area | Change and project impact |
| --- | --- |
| MCP server | FastMCP and FastMCP-Slim move from 4.2.6 to 4.2.7 with MCP and MCP Types at 2.3.0. The patch validates explicit background task results against output schemas, resolves respelled resource URIs before authorization, rejects circular mounts at `mount()`, and fixes a shutdown crash when a lifespan holds a task group. The project's `http_app` override now accepts and forwards the new `max_request_body_size` argument. The outer ingress limit reads the SDK route ceiling, so a smaller configured value refuses an oversized body before metadata inspection. The renamed `RedisEventLog` and the webhook event sources are not used here. The installed-wheel comparison now uses 4.2.6 as its previous arm. [SDK comparison](../reviewed-sdk-runtime.md#isolated-sdk-comparison) · [4.2.7](https://github.com/PrefectHQ/fastmcp/releases/tag/v4.2.7) · [Ingress regression](../../Server/tests/http/test_ingress_metadata_limits.py) |
| Python runtime | The floors rise to httpx 0.29.0, uvicorn 0.55.0, regex 2026.12.6 and pylint 4.1.5 (below 5). `uv lock --upgrade` also updates astroid, cachetools, coverage, cryptography 51.0.1, cyclopts, httpcore2 and httpx2 2.18.0, idna, opentelemetry-api, platformdirs 4.14.9, pydantic-settings and uncalled-for. The full Server suite passed apart from the seven .NET-dependent gzip tests that need a local `dotnet`. The `tools/tests` failures matched the pre-refresh baseline. |
| Unity packages | No Unity package moved. Test Framework 1.5 and Editor Coroutines 1.1.0 require a newer Editor than the supported Unity 2021.3 floor. |

The installed-wheel SDK comparison, the Unity launcher source pin and native
Editor runs were not executed in this environment. They need the CI workflow,
an advanced server commit and a licensed Editor respectively.
