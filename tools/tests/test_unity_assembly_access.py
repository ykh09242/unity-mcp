"""Keep Unity's in-process reflection in the active assembly load context."""

import re
from pathlib import Path

PACKAGE = Path(__file__).resolve().parents[2] / "MCPForUnity"


def unity_sources():
    for root in ("Editor", "Runtime"):
        for path in (PACKAGE / root).rglob("*.cs"):
            relative = path.relative_to(PACKAGE).as_posix()
            if not relative.startswith("Editor/ScriptDiagnosticsHost~/"):
                yield relative, path.read_text(encoding="utf-8-sig")


def assembly_consumers():
    yield from unity_sources()
    project = PACKAGE.parent / "TestProjects" / "UnityMCPTests"
    for root in ("Scripts", "Tests"):
        for path in (project / "Assets" / root).rglob("*.cs"):
            yield path.relative_to(project).as_posix(), path.read_text(encoding="utf-8-sig")


def test_unity_assembly_access_uses_compat_shim():
    # Include wrapped calls and aliases of AppDomain.CurrentDomain. CompilationPipeline
    # describes project build inputs and is independent of the loaded assembly list.
    access = re.compile(r"(\b\w+\s*)?\??\.\s*(GetAssemblies\s*\(|Location\b|Load\s*\()")
    unexpected = []
    for relative, source in assembly_consumers():
        if relative == "Runtime/Helpers/UnityAssembliesCompat.cs":
            continue
        for match in access.finditer(source):
            owner = (match.group(1) or "").strip()
            member = match.group(2)
            if (
                member.startswith("GetAssemblies")
                and owner == "CompilationPipeline"
                and relative == "Editor/Helpers/CompilationPipelineCompat.cs"
            ):
                continue
            if member.startswith("Load") and owner != "Assembly":
                continue
            if member == "Location":
                if owner == "HttpResponseHeader":
                    continue
                # HttpResponseMessage.Headers.Location is the redirect URI on CoreCLR.
                if (
                    relative == "Editor/Services/AssetGen/Http/AssetDownloadTransport.cs"
                    and source.endswith("response.Headers.Location", 0, match.end())
                ):
                    continue
                if owner in ("diagnostic", "d") and re.match(
                    r"\s*\.\s*(GetLineSpan|IsInSource)\b", source[match.end() :]
                ):
                    continue
            line = source.count("\n", 0, match.start()) + 1
            unexpected.append(f"{relative}:{line} {match.group()}")
    assert not unexpected, (
        "Use UnityAssembliesCompat or CompilationPipelineCompat, or classify this API:\n"
        + "\n".join(unexpected)
    )


def test_assembly_load_subscribers_detach_before_reload():
    # AppDomain outlives Editor code reloads on CoreCLR.
    changes = re.compile(r"\bAssemblyLoad\s*([+-]=)\s*([^;]*);")
    subscribers = {
        path: matches for path, source in unity_sources() if (matches := changes.findall(source))
    }
    pair = [("+=", "OnAssemblyLoaded"), ("-=", "OnAssemblyLoaded")]
    assert subscribers == {
        "Editor/Helpers/UnityTypeResolver.cs": pair,
        "Editor/Tools/ExecuteCode.cs": pair,
    }
    for path in subscribers:
        source = (PACKAGE / path).read_text(encoding="utf-8-sig")
        assert re.search(r"\bbeforeAssemblyReload\s*\+=\s*BeforeAssemblyReload\s*;", source), path
        callback = re.search(r"\bvoid\s+BeforeAssemblyReload\s*\(\s*\)\s*\{([^}]*)}", source)
        assert callback and changes.findall(callback[1]) == pair[1:], path
