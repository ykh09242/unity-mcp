#if MCP_FOR_UNITY_PHYSICS && MCP_FOR_UNITY_PHYSICS2D
using System;
using System.Collections.Generic;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.Physics
{
    internal static class PhysicsValidationOps
    {
        internal static bool TryReadFloat(JToken token, out float value)
        {
            value = 0f;
            if (!(token is JValue) || token.Type == JTokenType.Null)
                return false;
            try
            {
                value = token.ReadScalar<float>();
                return !float.IsNaN(value) && !float.IsInfinity(value);
            }
            catch (Exception ex) when (ex is FormatException || ex is InvalidCastException || ex is ArgumentException || ex is OverflowException)
            {
                return false;
            }
        }

        internal static bool OptionalFloat(ToolParams parameters, string name, float fallback, out float value)
        {
            var token = parameters.GetRaw(name);
            value = fallback;
            return token == null || token.Type == JTokenType.Null || TryReadFloat(token, out value);
        }

        internal static ErrorResponse RejectNullValues(JObject values)
        {
            foreach (var field in values.Properties())
                if (field.Value.Type == JTokenType.Null || (field.Value is JArray array && array.Any(item => item.Type == JTokenType.Null)))
                    return new ErrorResponse($"'{field.Path}' cannot contain null.");
            return null;
        }

        // Inactive colliders may have no attachedRigidbody. Stop at the closest body,
        // even if it is not a Rigidbody, so we never use a more distant dynamic body.
        private static Component OwningBody(Transform current)
        {
            // A CharacterController supplies its own collider. It does not own child colliders.
            if (current.TryGetComponent<CharacterController>(out var controller))
                return controller;
            for (; current != null; current = current.parent)
            {
                if (current.TryGetComponent<Rigidbody>(out var body))
                    return body;
                if (current.TryGetComponent<ArticulationBody>(out var articulation))
                    return articulation;
            }
            return null;
        }

        internal static JObject Observe(Component target, JObject requested = null)
        {
            try
            {
                JObject fields = PostEditVerification.Properties(target, requested);
                if (target is Joint || target is Joint2D)
                {
                    JObject requestedFields = fields;
                    using var serialized = new SerializedObject(target);
                    var paths = new List<string>();
                    foreach (
                        string path in new[]
                        {
                            "m_ConnectedBody",
                            "m_Anchor",
                            "m_ConnectedAnchor",
                            "m_BreakForce",
                            "m_BreakTorque",
                            "m_EnableCollision",
                            "m_Motor",
                            "m_Limits",
                            "m_Spring",
                            "m_XDrive",
                            "m_YDrive",
                            "m_ZDrive",
                        }
                    )
                        if (serialized.FindProperty(path) != null)
                            paths.Add(path);
                    fields = PostEditVerification.Readback(target, paths);
                    fields["complete"] = (bool)fields["complete"] && (bool)requestedFields["complete"];
                    foreach (JToken finding in (JArray)requestedFields["findings"])
                        if (((JArray)fields["findings"]).Count < PostEditVerification.MaxFindings)
                            ((JArray)fields["findings"]).Add(finding.DeepClone());
                    fields["requested_fields"] = requestedFields;
                }
                var findings = new JArray();
                var components = PostEditVerification.Components(target.gameObject, out bool complete);
                bool has3D = false,
                    has2D = false;
                foreach (Component component in components)
                {
                    if (component == null)
                        findings.Add(new JObject { ["code"] = "missing_component" });
                    has3D |= component is Rigidbody || component is Collider;
                    has2D |= component is Rigidbody2D || component is Collider2D;
                    if (component is MeshCollider mesh && !mesh.convex)
                    {
                        if (OwningBody(mesh.transform) is Rigidbody body && !body.isKinematic)
                            findings.Add(new JObject { ["code"] = "non_convex_dynamic_mesh", ["component_id"] = mesh.GetInstanceIDCompat() });
                        if (mesh.isTrigger)
                            findings.Add(new JObject { ["code"] = "non_convex_trigger", ["component_id"] = mesh.GetInstanceIDCompat() });
                    }
                }
                if (has3D && has2D)
                    findings.Add(new JObject { ["code"] = "mixed_2d_3d_components" });
                foreach (JToken finding in (JArray)fields["findings"])
                    if (findings.Count < PostEditVerification.MaxFindings)
                        findings.Add(finding.DeepClone());
                var report = PostEditVerification.Summary(
                    "exact_physics_target; max16_component_slots; child_colliders_not_inspected; no_simulation",
                    fields["observed_values"],
                    findings,
                    complete && (bool)fields["complete"]
                );
                report["target_instance_id"] = target.GetInstanceIDCompat();
                report["game_object_instance_id"] = target.gameObject.GetInstanceIDCompat();
                report["retained_fields"] = fields;
                return report;
            }
            catch
            {
                return PostEditVerification.Unavailable("exact_physics_target", "observation_unavailable");
            }
        }

        internal static JObject ObserveAsset(UnityEngine.Object target, IEnumerable<string> paths)
        {
            try
            {
                var available = new JObject();
#if UNITY_6000_0_OR_NEWER
                if (target is PhysicsMaterial material)
#else
                if (target is PhysicMaterial material)
#endif
                {
                    available["dynamicFriction"] = material.dynamicFriction;
                    available["staticFriction"] = material.staticFriction;
                    available["bounciness"] = material.bounciness;
                    available["frictionCombine"] = material.frictionCombine.ToString();
                    available["bounceCombine"] = material.bounceCombine.ToString();
                }
                else if (target is PhysicsMaterial2D material2D)
                {
                    available["friction"] = material2D.friction;
                    available["bounciness"] = material2D.bounciness;
                }
                else
                    return PostEditVerification.Unavailable("exact_physics_material", "unsupported_material_type");
                var values = new JObject();
                bool complete = true;
                int count = 0;
                foreach (string path in paths)
                {
                    if (++count > 64)
                    {
                        complete = false;
                        break;
                    }
                    if (available.TryGetValue(path, out JToken value))
                    {
                        values[path] = value.DeepClone();
                        if (value.Type == JTokenType.Float && (double.IsNaN(value.Value<double>()) || double.IsInfinity(value.Value<double>())))
                            complete = false;
                    }
                    else
                        complete = false;
                }
                var report = PostEditVerification.Summary("exact_physics_material", values, complete: complete);
                report["target_instance_id"] = target.GetInstanceIDCompat();
                return report;
            }
            catch
            {
                return PostEditVerification.Unavailable("exact_physics_asset", "observation_unavailable");
            }
        }

        private const string Cat_NonConvexMesh = "non_convex_mesh";
        private const string Cat_MissingRigidbody = "missing_rigidbody";
        private const string Cat_NonUniformScale = "non_uniform_scale";
        private const string Cat_FastObjectDiscrete = "fast_object_discrete";
        private const string Cat_MissingPhysicsMaterial = "missing_physics_material";
        private const string Cat_CollisionMatrix = "collision_matrix";
        private const string Cat_Mixed2D3D = "mixed_2d_3d";

        public static object Validate(JObject @params)
        {
            var p = new ToolParams(@params);
            string dimension;
            try
            {
                dimension = ToolParams.Choice(p.GetRaw("dimension"), "dimension", "both", "3d", "2d", "both");
            }
            catch (ArgumentException ex)
            {
                return new ErrorResponse(ex.Message);
            }
            string targetStr = p.Get("target");
            string searchMethod = p.Get("search_method");
            if (
                !PaginationBounds.TryRead(
                    @params["page_size"] ?? @params["pageSize"],
                    50,
                    1,
                    PaginationBounds.MaxPageSize,
                    "page_size",
                    out int pageSize,
                    out string pageError
                ) || !PaginationBounds.TryRead(@params["cursor"], 0, 0, int.MaxValue, "cursor", out int cursor, out pageError)
            )
                return new ErrorResponse(pageError);

            var warnings = new PagedWarnings(cursor, pageSize);
            var categoryCounts = new Dictionary<string, int>
            {
                { Cat_NonConvexMesh, 0 },
                { Cat_MissingRigidbody, 0 },
                { Cat_NonUniformScale, 0 },
                { Cat_FastObjectDiscrete, 0 },
                { Cat_MissingPhysicsMaterial, 0 },
                { Cat_CollisionMatrix, 0 },
                { Cat_Mixed2D3D, 0 },
            };
            int scanned = 0;

            if (!string.IsNullOrEmpty(targetStr))
            {
                GameObject go = GameObjectLookup.FindMutationTarget(
                    @params["target"],
                    searchMethod ?? (@params["target"].Type == JTokenType.String ? "by_name" : null),
                    true
                );
                if (go == null)
                    return new ErrorResponse($"Target GameObject '{targetStr}' not found.");

                ValidateGameObject(go, dimension, warnings, categoryCounts);
                scanned = 1;
            }
            else
            {
                var rootObjects = GetAllRootGameObjects();
                foreach (var root in rootObjects)
                {
                    ValidateRecursive(root, dimension, warnings, categoryCounts, ref scanned);
                }

                if (dimension != "2d")
                    CheckCollisionMatrix(warnings, categoryCounts);
            }

            int totalWarnings = warnings.Count;
            int clampedCursor = Math.Min(cursor, totalWarnings);
            var page = warnings.Page;
            long next = (long)clampedCursor + page.Count;
            int? nextCursor = (next < totalWarnings) ? (int?)next : null;

            return new
            {
                success = true,
                message = totalWarnings == 0
                    ? $"No physics warnings found ({scanned} object(s) scanned)."
                    : $"Found {totalWarnings} warning(s) across {scanned} object(s).",
                data = new
                {
                    warnings = page,
                    warning_count = totalWarnings,
                    objects_scanned = scanned,
                    page_size = pageSize,
                    max_page_size = PaginationBounds.MaxPageSize,
                    cursor = clampedCursor,
                    next_cursor = nextCursor,
                    summary = categoryCounts,
                },
            };
        }

        private sealed class PagedWarnings
        {
            private readonly int cursor;
            private readonly int pageSize;
            public int Count { get; private set; }
            public List<string> Page { get; } = new List<string>();

            public PagedWarnings(int cursor, int pageSize)
            {
                this.cursor = cursor;
                this.pageSize = pageSize;
            }

            public void Add(Func<string> message)
            {
                if (Count >= cursor && Page.Count < pageSize)
                    Page.Add(message());
                Count++;
            }
        }

        private static void ValidateRecursive(GameObject go, string dimension, PagedWarnings warnings, Dictionary<string, int> categoryCounts, ref int scanned)
        {
            ValidateGameObject(go, dimension, warnings, categoryCounts);
            scanned++;

            for (int i = 0; i < go.transform.childCount; i++)
            {
                ValidateRecursive(go.transform.GetChild(i).gameObject, dimension, warnings, categoryCounts, ref scanned);
            }
        }

        private static void ValidateGameObject(GameObject go, string dimension, PagedWarnings warnings, Dictionary<string, int> categoryCounts)
        {
            bool check3D = dimension == "3d" || dimension == "both";
            bool check2D = dimension == "2d" || dimension == "both";
            Rigidbody rb = null;
            Collider[] colliders3D = null;
            Collider2D[] colliders2D = null;

            // Check 1: MeshCollider without Convex on non-kinematic Rigidbody
            if (check3D)
            {
                rb = go.GetComponent<Rigidbody>();
                colliders3D = go.GetComponents<Collider>();
                var owner = colliders3D.Length > 0 ? OwningBody(go.transform) : null;
                if (owner is Rigidbody body && !body.isKinematic)
                {
                    foreach (var collider in colliders3D)
                    {
                        if (collider is MeshCollider mc && !mc.convex)
                        {
                            warnings.Add(() => $"MeshCollider on '{go.name}' must be Convex for non-kinematic Rigidbody.");
                            categoryCounts[Cat_NonConvexMesh]++;
                        }
                    }
                }

                // Check 2: Collider without a body on a non-static object
                if (colliders3D.Length > 0 && owner == null && GameObjectUtility.GetStaticEditorFlags(go) == 0)
                {
                    bool hasAnimator = go.GetComponent<Animator>() != null || HasAnimatorInParent(go);
                    if (hasAnimator)
                    {
                        warnings.Add(() => $"'{go.name}' has a Collider but no Rigidbody. Moving it via Transform causes broadphase rebuild every frame.");
                    }
                    else
                    {
                        warnings.Add(() => $"[Info] '{go.name}' has a Collider but no Rigidbody. This is fine if the object isn't moved at runtime.");
                    }
                    categoryCounts[Cat_MissingRigidbody]++;
                }
            }

            if (check2D)
            {
                colliders2D = go.GetComponents<Collider2D>();
                if (colliders2D.Length > 0 && go.GetComponentInParent<Rigidbody2D>(true) == null && GameObjectUtility.GetStaticEditorFlags(go) == 0)
                {
                    bool hasAnimator = go.GetComponent<Animator>() != null || HasAnimatorInParent(go);
                    if (hasAnimator)
                    {
                        warnings.Add(() => $"'{go.name}' has a Collider2D but no Rigidbody2D. Moving it via Transform causes broadphase rebuild every frame.");
                    }
                    else
                    {
                        warnings.Add(() => $"[Info] '{go.name}' has a Collider2D but no Rigidbody2D. This is fine if the object isn't moved at runtime.");
                    }
                    categoryCounts[Cat_MissingRigidbody]++;
                }
            }

            // Check 3: Non-uniform scale
            {
                var scale = go.transform.lossyScale;
                bool hasCollider = go.GetComponent<Collider>() != null || go.GetComponent<Collider2D>() != null;
                if (hasCollider)
                {
                    bool nonUniform = Mathf.Abs(scale.x - scale.y) > 0.01f || Mathf.Abs(scale.y - scale.z) > 0.01f;
                    if (nonUniform)
                    {
                        warnings.Add(() => $"'{go.name}' has non-uniform scale ({scale.x:F2}, {scale.y:F2}, {scale.z:F2}) which degrades physics performance.");
                        categoryCounts[Cat_NonUniformScale]++;
                    }
                }
            }

            // Check 4: Fast object with Discrete collision detection
            if (check3D)
            {
                if (rb != null && rb.collisionDetectionMode == CollisionDetectionMode.Discrete)
                {
                    string nameLower = go.name.ToLowerInvariant();
                    if (nameLower.Contains("bullet") || nameLower.Contains("projectile") || nameLower.Contains("fast"))
                    {
                        warnings.Add(() =>
                            $"'{go.name}' uses Discrete collision detection but appears to be a fast-moving object. Consider ContinuousDynamic."
                        );
                        categoryCounts[Cat_FastObjectDiscrete]++;
                    }
                }
            }

            // Check 5: Missing physics material
            if (check3D)
            {
                foreach (var col in colliders3D)
                {
                    if (col.sharedMaterial == null)
                    {
                        warnings.Add(() => $"[Info] Collider ({col.GetType().Name}) on '{go.name}' has no physics material (using defaults).");
                        categoryCounts[Cat_MissingPhysicsMaterial]++;
                    }
                }
            }

            if (check2D)
            {
                foreach (var col in colliders2D)
                {
                    if (col.sharedMaterial == null)
                    {
                        warnings.Add(() => $"[Info] Collider2D ({col.GetType().Name}) on '{go.name}' has no physics material (using defaults).");
                        categoryCounts[Cat_MissingPhysicsMaterial]++;
                    }
                }
            }

            // Check 7: 2D/3D physics mixing
            if (dimension == "both")
            {
                bool has3D = rb != null || go.GetComponent<Collider>() != null;
                bool has2D = go.GetComponent<Rigidbody2D>() != null || go.GetComponent<Collider2D>() != null;

                if (has3D && has2D)
                {
                    warnings.Add(() =>
                    {
                        var components3D = new List<string>();
                        var components2D = new List<string>();

                        if (rb != null)
                            components3D.Add("Rigidbody");
                        foreach (var c in colliders3D)
                            components3D.Add(c.GetType().Name);

                        if (go.GetComponent<Rigidbody2D>() != null)
                            components2D.Add("Rigidbody2D");
                        foreach (var c in colliders2D)
                            components2D.Add(c.GetType().Name);

                        return $"'{go.name}' has both 3D ({string.Join(", ", components3D)}) and 2D ({string.Join(", ", components2D)}) physics components.";
                    });
                    categoryCounts[Cat_Mixed2D3D]++;
                }
            }
        }

        private static bool HasAnimatorInParent(GameObject go)
        {
            Transform parent = go.transform.parent;
            while (parent != null)
            {
                if (parent.GetComponent<Animator>() != null)
                    return true;
                parent = parent.parent;
            }
            return false;
        }

        // Check 6 (scene-wide): Unconfigured collision matrix
        private static void CheckCollisionMatrix(PagedWarnings warnings, Dictionary<string, int> categoryCounts)
        {
            var populatedLayers = new List<int>();
            for (int i = 0; i < 32; i++)
            {
                if (!string.IsNullOrEmpty(LayerMask.LayerToName(i)))
                    populatedLayers.Add(i);
            }

            bool allCollide = true;
            foreach (int i in populatedLayers)
            {
                foreach (int j in populatedLayers)
                {
                    if (j > i)
                        continue;
                    if (UnityEngine.Physics.GetIgnoreLayerCollision(i, j))
                    {
                        allCollide = false;
                        break;
                    }
                }
                if (!allCollide)
                    break;
            }

            if (allCollide && populatedLayers.Count > 2)
            {
                warnings.Add(() => "All layers are set to collide with all other layers. Consider disabling unused layer pairs for performance.");
                categoryCounts[Cat_CollisionMatrix]++;
            }
        }

        private static List<GameObject> GetAllRootGameObjects()
        {
            var roots = new List<GameObject>();
            for (int i = 0; i < UnityEngine.SceneManagement.SceneManager.sceneCount; i++)
            {
                var scene = UnityEngine.SceneManagement.SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                    roots.AddRange(scene.GetRootGameObjects());
            }
            return roots;
        }
    }
}

#endif
