using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Newtonsoft.Json.Linq;

// These stand-ins model hierarchy and stage boundaries; they do not execute Unity native APIs.
namespace UnityEngine
{
    public class Object { }
}

public sealed class GameObject : UnityEngine.Object
{
    public static readonly Dictionary<int, GameObject> Objects = new Dictionary<int, GameObject>();
    public readonly Transform transform;
    private readonly int id;
    public string name;
    public string prefabAssetPath;
    public Renderer renderer;
    public bool activeSelf = true;
    public bool activeInHierarchy => activeSelf && (transform.parent == null || transform.parent.gameObject.activeInHierarchy);

    public GameObject(string name, int id, GameObject parent = null)
    {
        this.name = name;
        this.id = id;
        transform = new Transform(this, parent?.transform);
        parent?.transform.children.Add(transform);
        Objects[id] = this;
    }

    public T[] GetComponentsInChildren<T>(bool includeInactive)
        where T : class => transform.Descendants().Where(t => includeInactive || t.gameObject.activeInHierarchy).Cast<T>().ToArray();

    public T[] GetComponents<T>() => new T[0];

    public int GetInstanceIDCompat() => id;
}

public class Component { }

public sealed class Transform
{
    public readonly GameObject gameObject;
    public readonly Transform parent;
    public readonly List<Transform> children = new List<Transform>();
    public string name => gameObject.name;
    public int childCount => children.Count;

    public Transform(GameObject go, Transform parent)
    {
        gameObject = go;
        this.parent = parent;
    }

    public IEnumerable<Transform> Descendants()
    {
        yield return this;
        foreach (var child in children)
        foreach (var t in child.Descendants())
            yield return t;
    }

    public bool IsChildOf(Transform ancestor) => this == ancestor || (parent != null && parent.IsChildOf(ancestor));
}

public sealed class Scene
{
    public GameObject[] roots = new GameObject[0];

    public GameObject[] GetRootGameObjects() => roots;
}

public static class SceneManager
{
    public static readonly Scene Active = new Scene();

    public static Scene GetActiveScene() => Active;
}

public sealed class PrefabStage
{
    public GameObject prefabContentsRoot;
}

public static class PrefabStageUtility
{
    public static PrefabStage Current;

    public static PrefabStage GetCurrentPrefabStage() => Current;
}

public static partial class GameObjectLookup
{
    public static GameObject FindById(int id) => GameObject.Objects.TryGetValue(id, out var go) ? go : null;
}

// Asset persistence is a controlled boundary. Response assembly and target lookup
// use production methods from ManagePrefabs.cs and GameObjectLookup.cs.
public static class AssetDatabase
{
    public static int PrefabSaveCalls;
    public static readonly Dictionary<string, GameObject> Prefabs = new(StringComparer.Ordinal);
    public static readonly Dictionary<string, UnityEngine.Object[]> MaterialContainers = new();

    public static UnityEngine.Object LoadMainAssetAtPath(string path) => Prefabs.TryGetValue(path, out var prefab) ? prefab : null;

    public static T LoadAssetAtPath<T>(string path)
        where T : class => LoadMainAssetAtPath(path) as T;

    public static string AssetPathToGUID(string path) => throw new InvalidOperationException("The fixture only creates a new asset");

    public static string GenerateUniqueAssetPath(string path) => path;

    public static UnityEngine.Object[] LoadAllAssetsAtPath(string path) => MaterialContainers[path];

    public static void SaveAssetIfDirty(Material material) => material.dirty = false;
}

public sealed class Material : UnityEngine.Object
{
    public bool dirty;
    public string ownershipProblem;
}

public sealed class Renderer
{
    public Material[] sharedMaterials;
}

public static class EditorUtility
{
    public static bool IsDirty(Material material) => material.dirty;
}

public sealed class AssetFolderScope : IDisposable
{
    public void EnsureParentDirectory(string path) { }

    public void Complete() { }

    public void Dispose() { }
}

public sealed partial class RuntimeMaterialTransaction : IDisposable
{
    private readonly List<(Material material, string path, Func<string> verify)> pendingSaves = new();
    private readonly List<(Renderer renderer, int slot, Material previous, Material owned)> assignments = new();

    public void Prepare(Renderer renderer, string path)
    {
        var material = new Material { dirty = true };
        AssetDatabase.MaterialContainers[path] = new UnityEngine.Object[] { material };
        pendingSaves.Add((material, path, () => material.ownershipProblem));
        assignments.Add((renderer, 0, renderer.sharedMaterials[0], material));
        renderer.sharedMaterials = new[] { material };
        CheckCreated(save: true);
    }

    public void Commit() { }

    public void RetainSavedDependencies(string path) { }

    public void Dispose() { }
}

public static class Selection
{
    public static GameObject activeGameObject;
}

public enum PrefabUnpackMode
{
    Completely,
}

public enum InteractionMode
{
    AutomatedAction,
    UserAction,
}

public static class Undo
{
    private static Action restoreLink;

    public static void IncrementCurrentGroup() { }

    public static int GetCurrentGroup() => 0;

    public static void SetCurrentGroupName(string name) { }

    public static void FlushUndoRecordObjects() { }

    public static void RecordLink(GameObject go)
    {
        string previousPath = go.prefabAssetPath;
        restoreLink = () => go.prefabAssetPath = previousPath;
    }

    public static void CollapseUndoOperations(int group) => restoreLink = null;

    public static void RevertAllDownToGroup(int group)
    {
        restoreLink?.Invoke();
        restoreLink = null;
    }
}

public static class PrefabUtility
{
    public static Action<GameObject> AfterUnpack;

    public static GameObject GetOutermostPrefabInstanceRoot(GameObject go) => go;

    public static void UnpackPrefabInstance(GameObject go, PrefabUnpackMode mode, InteractionMode action)
    {
        Undo.RecordLink(go);
        go.prefabAssetPath = null;
        AfterUnpack?.Invoke(go);
    }
}

public static class McpLog
{
    public static void Info(string message) { }

    public static void Error(string message) { }
}

public sealed class ErrorResponse
{
    public bool success = false;
    public string error;

    public ErrorResponse(string error)
    {
        this.error = error;
    }
}

public sealed class SuccessResponse
{
    public bool success = true;
    public object data;

    public SuccessResponse(string message, object data)
    {
        this.data = data;
    }
}

public static partial class ProductionResolver
{
    internal const string PreparedMaterialPath = "Assets/Materials/LinkedSource_mat.mat";

    private static (
        bool isValid,
        string errorMessage,
        string targetName,
        string finalPath,
        bool includeInactive,
        bool replaceExisting,
        bool unlinkIfInstance
    ) ValidateCreatePrefabParams(JObject p) =>
        (true, null, p["target"].ToString(), p["prefabPath"].ToString(), false, false, p.Value<bool>("unlinkIfInstance"));

    private static (bool isValid, string errorMessage, bool shouldUnlink) ValidateSourceObjectForPrefab(GameObject source, bool unlink) =>
        (true, null, unlink && source.prefabAssetPath != null);

    private static bool IsDirtyStageForAsset(string path) => false;

    private static ErrorResponse CheckPrefabSaveDestination(string path, string replacementGuid, GameObject linkedSource = null) =>
        replacementGuid == null && AssetDatabase.LoadMainAssetAtPath(path) == null ? null : new ErrorResponse("Expected an unused destination");

    private static void ValidateRuntimeMaterialPaths(GameObject source, string path) { }

    private static (int count, string error) PersistRuntimeMaterials(
        GameObject source,
        string path,
        AssetFolderScope folders,
        RuntimeMaterialTransaction materials
    )
    {
        if (source.renderer == null)
            return (0, null);
        materials.Prepare(source.renderer, PreparedMaterialPath);
        return (1, null);
    }

    private static bool SavePrefabForCreate(GameObject source, string path, InteractionMode mode)
    {
        AssetDatabase.PrefabSaveCalls++;
        AssetDatabase.Prefabs.Add(path, new GameObject("ActualSavedRoot", 123));
        source.prefabAssetPath = path;
        return true;
    }

    private static object SavedVerification(string path, int[] ids, string[] names, JObject changes) => new { path };
}

public static class PrefabTargetRegression
{
    private static int checks;
    private static int failures;

    private static GameObject Resolve(string target, bool includeInactive = false, bool expectAmbiguous = false)
    {
        var method = typeof(ProductionResolver).GetMethod("FindSceneObjectByName", BindingFlags.NonPublic | BindingFlags.Static);
        var args = method.GetParameters().Length == 2 ? new object[] { target, includeInactive } : new object[] { target, includeInactive, null };
        var result = (GameObject)method.Invoke(null, args);
        if (expectAmbiguous && (args.Length < 3 || args[2] == null || !args[2].ToString().Contains("ambiguous")))
            throw new Exception("Expected actionable ambiguity error");
        return result;
    }

    private static void Check(string name, Action check)
    {
        checks++;
        try
        {
            check();
            Console.WriteLine("PASS: " + name);
        }
        catch (Exception e)
        {
            failures++;
            Console.WriteLine("FAIL: " + name + " — " + e.GetBaseException().Message);
        }
    }

    private static void Equal(GameObject expected, GameObject actual)
    {
        if (expected != actual)
            throw new Exception("Wrong object resolved");
    }

    private static JObject Create(string target, string path, bool unlink = false)
    {
        var method = typeof(ProductionResolver).GetMethod("CreatePrefabFromGameObject", BindingFlags.NonPublic | BindingFlags.Static);
        var parameters = new JObject
        {
            ["target"] = target,
            ["prefabPath"] = path,
            ["unlinkIfInstance"] = unlink,
        };
        return JObject.FromObject(method.Invoke(null, new object[] { parameters }));
    }

    private static void CheckLinkedCreate(Action<Renderer> changeAfterUnpack, string expectedError = null)
    {
        const string originalLink = "Assets/Original.prefab";
        const string destination = "Assets/New.prefab";
        var originalAsset = new GameObject("OriginalAsset", 13);
        var source = new GameObject("LinkedSource", -9001)
        {
            prefabAssetPath = originalLink,
            renderer = new Renderer { sharedMaterials = new[] { new Material() } },
        };
        SceneManager.Active.roots = new[] { source };
        PrefabStageUtility.Current = null;
        AssetDatabase.Prefabs.Clear();
        AssetDatabase.Prefabs.Add(originalLink, originalAsset);
        AssetDatabase.PrefabSaveCalls = 0;
        AssetDatabase.MaterialContainers.Clear();
        bool unpacked = false;
        PrefabUtility.AfterUnpack = unpackedSource =>
        {
            if (unpackedSource != source || unpackedSource.prefabAssetPath != null)
                throw new Exception("Unexpected prefab unpack");
            unpacked = true;
            changeAfterUnpack(unpackedSource.renderer);
        };

        try
        {
            JObject result = Create(source.GetInstanceIDCompat().ToString(), destination, unlink: true);
            if (!unpacked)
                throw new Exception("Expected the linked source to reach the unpack boundary");
            if (AssetDatabase.LoadAssetAtPath<GameObject>(originalLink) != originalAsset)
                throw new Exception("The original prefab asset changed");
            if (expectedError != null)
            {
                if (result.Value<bool>("success") || result.Value<string>("error")?.Contains(expectedError) != true)
                    throw new Exception($"Expected '{expectedError}' before publication. Got {result}");
                if (AssetDatabase.PrefabSaveCalls != 0 || AssetDatabase.LoadMainAssetAtPath(destination) != null)
                    throw new Exception("A refused prefab create attempted to publish the destination");
                if (source.prefabAssetPath != originalLink)
                    throw new Exception("A refused prefab create changed the source link");
                return;
            }

            if (!result.Value<bool>("success") || result["data"].Value<int>("materialsPersisted") != 1)
                throw new Exception($"Expected a successful create with a prepared material. Got {result}");
            if (AssetDatabase.PrefabSaveCalls != 1 || AssetDatabase.LoadMainAssetAtPath(destination) == null || source.prefabAssetPath != destination)
                throw new Exception("The prefab was not published and linked exactly once");
        }
        finally
        {
            PrefabUtility.AfterUnpack = null;
        }
    }

    public static int Main()
    {
        try
        {
            return RunFixture();
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static int RunFixture()
    {
        var root = new GameObject("Parent", 1);
        var cube = new GameObject("McpProbeCube", -19340, root);
        SceneManager.Active.roots = new[] { root };
        Check("negative instance ID", () => Equal(cube, Resolve("-19340")));
        Check("unique name", () => Equal(cube, Resolve("McpProbeCube")));
        Check("full hierarchy path", () => Equal(cube, Resolve("Parent/McpProbeCube")));
        Check("absolute hierarchy path", () => Equal(cube, Resolve("/Parent/McpProbeCube")));
        Check("missing ID does not select numeric name", () =>
        {
            var numeric = new GameObject("-123", 2, root);
            Equal(null, Resolve("-123"));
        });
        Check("overflow ID does not select numeric name", () =>
        {
            var numeric = new GameObject("2147483648", 6, root);
            Equal(null, Resolve("2147483648"));
        });
        var elsewhere = new GameObject("OtherScene", -42);
        Check("ID outside active scene/stage", () => Equal(null, Resolve("-42")));
        cube.activeSelf = false;
        Check("inactive ID excluded", () => Equal(null, Resolve("-19340")));
        Check("inactive ID explicitly included", () => Equal(cube, Resolve("-19340", true)));
        cube.activeSelf = true;
        root.activeSelf = false;
        Check("inactive ancestor excluded", () => Equal(null, Resolve("Parent")));
        root.activeSelf = true;
        var duplicate = new GameObject("McpProbeCube", 3, root);
        Check("duplicate name rejected", () => Equal(null, Resolve("McpProbeCube", false, true)));
        Check("duplicate hierarchy path rejected", () => Equal(null, Resolve("Parent/McpProbeCube", false, true)));
        Check("ID disambiguates duplicate name", () => Equal(cube, Resolve("-19340")));
        var stageRoot = new GameObject("StageRoot", 4);
        var stageChild = new GameObject("McpProbeCube", 5, stageRoot);
        PrefabStageUtility.Current = new PrefabStage { prefabContentsRoot = stageRoot };
        Check("prefab stage name precedence", () => Equal(stageChild, Resolve("McpProbeCube")));
        Check("prefab stage ID", () => Equal(stageChild, Resolve("5")));
        Check("prefab stage path", () => Equal(stageChild, Resolve("StageRoot/McpProbeCube")));
        var metadataSource = new GameObject("MetadataSource", -9000, root);
        Check("create reports actual saved root identity without renaming source", () =>
        {
            var result = Create("MetadataSource", "Assets/ProbeCube.prefab");
            if (!result.Value<bool>("success"))
                throw new Exception(result.ToString());
            var data = result["data"];
            if (data.Value<string>("rootObjectName") != "ActualSavedRoot" || data.Value<string>("rootObjectPath") != "ActualSavedRoot")
                throw new Exception("Saved root identity was omitted or guessed from source/file name");
            if (
                data.Value<string>("instanceName") != "MetadataSource"
                || metadataSource.name != "MetadataSource"
                || metadataSource.transform.parent != root.transform
            )
                throw new Exception("Source instance name or hierarchy changed");
        });
        Check("flat name cannot impersonate a hierarchy path", () =>
        {
            var flat = new GameObject("Outer/Inner", 7);
            SceneManager.Active.roots = new[] { root, flat };
            Equal(flat, Resolve("7"));
            Equal(null, Resolve("Outer/Inner"));
            Equal(null, Resolve("/Outer/Inner"));
            var outer = new GameObject("Outer", 8);
            var inner = new GameObject("Inner", 9, outer);
            SceneManager.Active.roots = new[] { root, flat, outer };
            Equal(inner, Resolve("Outer/Inner"));
            Equal(inner, Resolve("/Outer/Inner"));
        });
        Check("flat prefab-stage name cannot shadow a real scene hierarchy path", () =>
        {
            var outer = new GameObject("StageLike", 10);
            var inner = new GameObject("ActualChild", 11, outer);
            SceneManager.Active.roots = new[] { root, outer };
            var flat = new GameObject("StageLike/ActualChild", 12);
            PrefabStageUtility.Current = new PrefabStage { prefabContentsRoot = flat };
            Equal(flat, Resolve("12"));
            Equal(inner, Resolve("StageLike/ActualChild"));
            Equal(inner, Resolve("/StageLike/ActualChild"));
        });
        Check("changed material ownership refuses prefab publication and restores the original link", () =>
            CheckLinkedCreate(renderer => renderer.sharedMaterials[0].ownershipProblem = "Material ownership changed", "Material ownership changed")
        );
        Check("changed material container refuses prefab publication and restores the original link", () =>
            CheckLinkedCreate(
                _ => AssetDatabase.MaterialContainers[ProductionResolver.PreparedMaterialPath] = new UnityEngine.Object[] { new Material() },
                "changed before saving"
            )
        );
        Check("dirty material refuses prefab publication and restores the original link", () =>
            CheckLinkedCreate(renderer => renderer.sharedMaterials[0].dirty = true, "was edited after preparation")
        );
        Check("changed renderer slot refuses prefab publication and restores the original link", () =>
            CheckLinkedCreate(renderer => renderer.sharedMaterials[0] = new Material(), "Renderer materials changed")
        );
        Check("unchanged prepared material publishes exactly once and relinks the source", () => CheckLinkedCreate(_ => { }));
        Console.WriteLine($"RESULT: {checks - failures}/{checks} passed");
        return failures == 0 ? 0 : 1;
    }
}
