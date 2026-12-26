# Python protocol and model review for December 26, 2026

This is the protocol portion of the [refresh plan](dependency-refresh-plan-2026-12-26.md).
The starting point is beta `ccb697ed47388ecab3189eb73f1e6462aa3e9217`.
Results below describe a Windows x64 working tree based on that commit. The comparison
records the base SHA and the actual application wheel digest separately.

## Release interval

The [FastMCP release](https://github.com/PrefectHQ/fastmcp/releases/tag/v4.2.11)
on December 22 and the [MCP SDK release](https://github.com/modelcontextprotocol/python-sdk/releases/tag/v2.4.1)
on December 23 were the only newer stable releases of these packages on PyPI.
The latest stable versions all support Python 3.11. The FastMCP 4.2.11a1
prerelease's proxy session change was dropped before the stable release.
The parallel FastMCP 3.4.17 maintenance release does not apply to this 4.x installation.

| Distribution and reviewed change | Project decision and check |
| --- | --- |
| FastMCP and [Slim](https://pypi.org/project/fastmcp-slim/4.2.11/) 4.2.10 to 4.2.11 · [session and task ownership](https://github.com/PrefectHQ/fastmcp/pull/7612) | Adopt the verified identity behavior. The modern discovery transform uses the SDK session scope key with project and owner. Exercise two synthetic identities with the same client ID, both with distinct subjects and without subjects. A selection must stay with the caller that made it. Recheck private wait binding, receipt replay and listener scope. The server implements its own wait adapter and does not install the mounted FastMCP Tasks worker. |
| FastMCP 4.2.11 · [root schema references](https://github.com/PrefectHQ/fastmcp/pull/7613) | Adopt the generated class binding in the client. The wheel comparison exercises result hydration on two positional array shapes. Those fixtures do not exercise every recursive schema. Keep the application's explicit schema and response limits. |
| FastMCP 4.2.11 · [client teardown](https://github.com/PrefectHQ/fastmcp/pull/7606) | Accept the upstream cleanup of stale session holds. The comparison closes each client context in its owning task. A context entered and exited by different long-lived tasks remains outside this check. No default request deadline changed in this interval. |
| FastMCP 4.2.11 · [resource templates](https://github.com/PrefectHQ/fastmcp/pull/7616) and [cached visibility](https://github.com/PrefectHQ/fastmcp/pull/7617) | Keep the safer SDK matcher and verify resource and template listings. The server uses local resources, scoped catalog state and packaged Skills. No proxy, remote event source, generative UI, OpenAPI provider or SDK response cache was enabled. Keep the project's visibility and authorization checks. |
| FastMCP 4.2.11 · [OAuth limits](https://github.com/PrefectHQ/fastmcp/pull/7615), [token refresh](https://github.com/PrefectHQ/fastmcp/pull/7614) and optional extras | The local server uses its own authentication and command limits. The OAuth provider routes, workload grants, Code Mode and optional worker APIs do not replace them. The lock has truststore 0.10.5. The server CLI uses Click, independent of the upstream FastMCP CLI coercion changes. |
| [MCP](https://pypi.org/project/mcp/2.4.1/) 2.4.0 to 2.4.1 · [modern JSON decoder](https://github.com/modelcontextprotocol/python-sdk/pull/4170) | Adopt bounded decoding on the actual Streamable HTTP endpoint. With eight nested arrays in capability extension metadata both versions accepted discovery. At 200 levels the old transport returned HTTP 200. The candidate returns HTTP 400 with JSON-RPC code `-32700`, retains the original request ID and omits the result. Legacy initialization and listing still work. |
| [MCP Types](https://pypi.org/project/mcp-types/2.4.1/) 2.4.0 to 2.4.1 · [elicitation lists](https://github.com/modelcontextprotocol/python-sdk/pull/4173) | Direct model validation accepted 1,000 and 1,001 strings before the update. The candidate accepts 1,000 and rejects 1,001 with `too_long`. Scene continuation uses a single path and keeps its own input and replay checks. No multi-select interface was added. |
| MCP 2.4.1 · [logging bounds](https://github.com/modelcontextprotocol/python-sdk/pull/4166) | Upstream's Rich handler now bounds message rendering. Application logging and response admission have independent limits. Keep the existing log filters. Documentation and onboarding updates do not change these call sites. |
| [Pydantic 2.14.4](https://pypi.org/project/pydantic/2.14.4/) and [Core 2.50.5](https://pypi.org/project/pydantic-core/2.50.5/) | No newer stable release. Preserve omission versus explicit null, false and integer zero in scene edits. Check signed, unsigned, decimal and nested custom tool inputs independently of Pydantic's implicit conversions. |

The [December 22 FastMCP advisories](https://github.com/PrefectHQ/fastmcp/security/advisories)
cover session ownership (`GHSA-6hqr-xhrp-282v`), client schema binding
(`GHSA-c2xp-w798-5c6j`), OAuth bodies (`GHSA-qj57-rjw3-rgx3`) and mounted
workers (`GHSA-rr78-9cpj-xghq`). The separate TypeScript advisory does not
apply to the Python installation. The selected wheels were not yanked.
The two FastMCP packages declare Apache-2.0 and the other four declare MIT.
PyPI's wheel provenance API identified the MCP project's release workflow
for both MCP packages and Pydantic's CI workflow for its Python wheel.
The endpoint returned 404 for the two FastMCP wheels and the Windows CPython
3.14 Core wheel. The comparison requires lock hashes independently of provenance
metadata. An unavailable attestation remains unverified.

## Compatibility decisions and evidence

**OPT-12.** The previous generated manifest listed only three distributions.
An injected Slim version of 0.0.1 left receipts eligible and both protocol
versions of `mcpforunity://doctor/runtime` reported support. Pin Slim directly
and generate all four rows from the exact requirements and lock. Reject pairs
that disagree even when both input files contain the same mismatch. The
existing shared version reader now covers the implementation as well as its
wrapper. With only Slim changed, diagnostics identify the override and advise
`install_reviewed_sdk`. Receipt, wait, Skills and scene-input adapters decline
activation. Modern tool selection falls back to the static profile. Ordinary
legacy connection selection has its own contract.

**SDK-1.** Advancing the manifest alone made the prior 2.4.0 SDK's ordinary
discovery and listing responses fail admission. Both versions implement the
same validation-only `Result.__get_pydantic_core_schema__` hook and
`enable_collection_fail_fast` routine. Compared their source in the two
installed environments. Accept these two MCP Types versions only for this
hook, retain the identity check and reject custom serializers or results that
exceed the byte budget. Keep the adapter gate on the exact new quartet. On
the previous SDK, modern discovery with and without identity, legacy listing,
scene edit presence and the response hook controls passed after this change.

**Public contracts.** On Python 3.14.11 both sets produced the same normalized
`legacy` and `2026-07-28` listing file, SHA-256
`e54e64c40fb83257f86921bc29b9150b9fbe9caeb77ea048952a2ddad6a95e72`.
No [public fixture](../../Server/tests/fixtures/public_mcp_contracts.json)
change was needed. The runtime doctor adds the Slim version to the existing
package maps. This diagnostic value does not alter tool schemas.

**Installed dispatch comparison.** The follow-up to `55304ca55` adds a
separate in-memory SDK application to the [wheel probe](../../tools/experiments/dependencies/sdk_probe.py).
The comparison checks the input schemas of a project-defined tool,
`execute_custom_tool` and `batch_execute` in both protocol modes across the
three installations. It records 13 successful calls per mode. The native-only
batch is the control. Each of three inputs then goes through direct custom
execution, the explicit wrapper, a custom-only batch and a mixed batch.
The direct and wrapped calls apply the descriptor default of 7 only when
`input_id` is omitted. Batch members retain the original omission.
Explicit null and zero survive all four routes, as do the independent
`inputId: false` and nested `Value` fields. Comparing serialized JSON keeps
false distinct from numeric zero. Adding an unregistered member after a
valid one must fail without a send. The probe simulates project selection,
the Editor command limit and the final send. Registration, listing, SDK
decoding, wrapper validation and batch admission use the production code.
The initial comparison below predates these additional dispatch assertions.
The integrated rerun on application revision `0c25be57f` with the updated
probe passed on CPython 3.11.15 and 3.14.11. Each interpreter tested three
installs of its own wheel with the combined dependency lock. Both modes
matched for all 13 calls and rejected the invalid member before dispatch.
The Python 3.14 wheel build had exceeded its 150-second limit during a prior
concurrent run. The final comparison used the same limit.
The wheel SHA-256 was `2d50cb26bd28f59508b3acc236d93a54bf3497c3a0811761a8ef5c7076b50359`
on 3.11 and `863884bb646c9e5971d925c700353ed78a31fdf9286121bdd95657840c377121`
on 3.14.

**Executed controls.** The initial comparison built one wheel on each of
CPython 3.11.15 and 3.14.11 using uv 0.14.0. On both interpreters, the
previous set, reviewed set and Slim-only override produced equal hydrated
results for short and complete arrays in both protocols and received a
modern list-change notification. Only the reviewed set opened both stores.
The earlier installed wheel also passed both same-client selection controls,
including the subjectless case. They are regression coverage, with no claim
of an observed cross-user leak in this application.

On Python 3.14 the candidate's focused SDK, HTTP, scene-edit, discovery and
response-limit run passed 121 cases. Another selection passed 423 cases
including registration, custom batches, alias retention, oversized execution
receipts and Skills. The selections overlap. The previous SDK passed seven
targeted controls after the response hook adjustment. The manifest and
diagnostic benchmark passed 40 tests. Scoped formatting and the repository's
two lint import layouts passed for eleven changed Python files.

**Scope.** Local tests used synthetic identities, private stores, a loopback
server and simulated Unity command dispatch. They do not establish behavior
on a hosted service, in a running Unity project, or after a deployed rollback.
To roll back the SDK change, restore the preceding server wheel and matching
lock together. The comparison's deliberately mixed installation only tests
failure handling. See the [reproduction instructions](../reviewed-sdk-runtime.md#isolated-sdk-comparison).
