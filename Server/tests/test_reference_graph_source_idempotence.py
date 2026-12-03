import json

import pytest

from services.reference_graph.analysis import Analysis
from services.reference_graph.store import Edge, Observation, RevisionConflict
from tests.test_reference_graph_operations import setup  # noqa: F401


@pytest.mark.asyncio
@pytest.mark.parametrize("action", ["set_source", "import_config"])
async def test_source_resubmission_preserves_evidence_worker_and_watch(
    setup, tmp_path, monkeypatch, action
):
    service, ctx = setup
    root = tmp_path / "settings"
    root.mkdir()
    config = {
        "root": str(root),
        "include": ["*.json"],
        "mappings": [{"field": "/id", "scheme": "guid"}],
    }
    options = {"id": "test", "config": config, "expected_version": 0}
    if action == "import_config":
        options.update(kind="source", reauthorize=True)
    monkeypatch.setenv("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", json.dumps([str(root)]))
    provider = "external:test"
    try:
        entry, _ = await service.resolve(ctx, "status")
        workspace = entry.workspace
        workspace.store._budget.grow()
        assert await entry.engine.reconcile()
        closed, started = [], []
        monkeypatch.setattr(
            entry.engine.external_changes, "close", lambda name=None: closed.append(name)
        )
        monkeypatch.setattr(service, "start", lambda *_, **__: started.append(True))
        assert (await service.execute(ctx, action, options))["data"]["version"] == 1
        assert workspace.acquire("worker")
        generation = workspace.observe(
            "worker", Observation("owner", provider, "hash", source_version=1)
        )
        workspace.publish(
            "worker", "owner", provider, generation, Analysis([Edge("target", "reference")])
        )
        revision = workspace.store.revision()
        closed.clear()
        started.clear()
        options.update(
            expected_version=1,
            config={
                **config,
                "exclude": [],
                "git_revision": False,
                "mappings": [{**config["mappings"][0], "mode": "single", "values": {}}],
            },
        )
        assert (await service.execute(ctx, action, options))["data"]["version"] == 1
        with pytest.raises(RevisionConflict):
            await service.execute(ctx, action, {**options, "expected_version": 0})
        with monkeypatch.context() as revoked:
            revoked.setenv("UNITY_MCP_REFERENCE_GRAPH_LOCAL_ROOTS", "[]")
            with pytest.raises(PermissionError):
                await service.execute(ctx, action, options)
        assert workspace.store.revision() == revision
        assert workspace.store.query("owner")["edges"][0]["stale"] is False
        assert workspace.renew("worker")
        assert not closed and not started

        options["config"]["include"] = ["public/*.json"]
        assert (await service.execute(ctx, action, options))["data"]["version"] == 2
        assert workspace.store.query("owner")["edges"] == []
        assert not workspace.renew("worker")
        assert closed == [provider] and started == [True]
    finally:
        await service.aclose()
