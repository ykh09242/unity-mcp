using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Services.Transport;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.ProBuilder
{
    /// <summary>
    /// Tool for managing Unity ProBuilder meshes for in-editor 3D modeling.
    /// Requires com.unity.probuilder package to be installed.
    ///
    /// SHAPE CREATION:
    ///   - create_shape: Create ProBuilder primitive with real dimensions via Generate* methods
    ///     Shape types: Cube, Cylinder, Sphere, Plane, Cone, Torus, Pipe, Arch, Stair, CurvedStair, Door, Prism
    ///     Each shape accepts type-specific parameters (radius, height, steps, segments, etc.)
    ///   - create_poly_shape: Create from 2D polygon footprint (points, extrudeHeight, flipNormals)
    ///
    /// MESH EDITING:
    ///   - extrude_faces: Extrude faces (faceIndices, distance, method: FaceNormal/VertexNormal/IndividualFaces)
    ///   - extrude_edges: Extrude edges (edgeIndices or edges [{a,b},...], distance, asGroup)
    ///   - bevel_edges: Bevel edges (edgeIndices or edges [{a,b},...], amount 0-1)
    ///   - subdivide: Subdivide faces (faceIndices optional)
    ///   - delete_faces: Delete faces (faceIndices)
    ///   - bridge_edges: Bridge two open edges (edgeA, edgeB as {a,b} pairs, allowNonManifold)
    ///   - connect_elements: Connect edges/faces (edgeIndices or faceIndices)
    ///   - detach_faces: Detach faces (faceIndices, deleteSourceFaces)
    ///   - flip_normals: Flip face normals (faceIndices)
    ///   - merge_faces: Merge faces into one (faceIndices)
    ///   - combine_meshes: Combine ProBuilder objects (targets list)
    ///   - merge_objects: Merge objects (auto-converts non-ProBuilder), convenience wrapper (targets, name)
    ///   - duplicate_and_flip: Create double-sided geometry (faceIndices)
    ///   - create_polygon: Connect existing vertices into a new face (vertexIndices, unordered)
    ///
    /// VERTEX OPERATIONS:
    ///   - merge_vertices: Collapse vertices to single point (vertexIndices, collapseToFirst)
    ///   - weld_vertices: Weld vertices within proximity radius (vertexIndices, radius)
    ///   - split_vertices: Split shared vertices (vertexIndices)
    ///   - move_vertices: Translate vertices (vertexIndices, offset [x,y,z])
    ///   - insert_vertex: Insert vertex on edge or face (edge {a,b} or faceIndex + point [x,y,z])
    ///   - append_vertices_to_edge: Insert evenly-spaced points on edges (edgeIndices or edges, count)
    ///
    /// SELECTION:
    ///   - select_faces: Select faces by criteria (direction, growAngle, floodAngle, loop, ring)
    ///
    /// UV &amp; MATERIALS:
    ///   - set_face_material: Assign material to faces (faceIndices, materialPath)
    ///   - set_face_color: Set vertex color (faceIndices, color [r,g,b,a])
    ///   - set_face_uvs: Set UV params (faceIndices, scale, offset, rotation, flipU, flipV)
    ///
    /// QUERY:
    ///   - get_mesh_info: Get mesh details (face count, vertex count, bounds, materials, edges with positions)
    ///   - convert_to_probuilder: Convert standard mesh to ProBuilder
    /// </summary>
#if UNITY_7000_0_OR_NEWER
    [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
    [McpForUnityTool("manage_probuilder", AutoRegister = false, Group = "probuilder")]
    public static class ManageProBuilder
    {
        // ProBuilder types resolved via reflection (optional package)
        internal static Type _proBuilderMeshType;
        private static Type _shapeGeneratorType;
        internal static Type _shapeTypeEnum;
        private static Type _extrudeMethodEnum;
        private static Type _extrudeElementsType;
        private static Type _bevelType;
        private static Type _deleteElementsType;
        private static Type _appendElementsType;
        private static Type _connectElementsType;
        private static Type _mergeElementsType;
        private static Type _combineMeshesType;
        private static Type _surfaceTopologyType;
        internal static Type _faceType;
        internal static Type _edgeType;
        private static Type _editorMeshUtilityType;
        private static Type _meshImporterType;
        internal static Type _smoothingType;
        internal static Type _meshValidationType;
        private static Type _pivotLocationType;
        private static Type _vertexEditingType;
        private static Type _elementSelectionType;
        private static Type _axisEnum;
        private static bool _typesResolved;
        private static bool _proBuilderAvailable;

        internal static bool LegacyMesh => _proBuilderMeshType?.FullName == "ProBuilder.Core.pb_Object";

        internal static Material LegacyFaceMaterial(PropertyInfo material, object face)
        {
            var faceMaterial = (Material)material.GetValue(face);
            // ProBuilder 3.0's native submesh builder retains destroyed material wrappers as distinct slots.
            return ReferenceEquals(faceMaterial, null)
                ? (Material)_proBuilderMeshType.Assembly.GetType("ProBuilder.Core.pb_Constant")?.GetProperty("DefaultMaterial")?.GetValue(null)
                : faceMaterial;
        }

        internal static Type InstalledMeshType =>
            Type.GetType("UnityEngine.ProBuilder.ProBuilderMesh, Unity.ProBuilder") ?? Type.GetType("ProBuilder.Core.pb_Object, ProBuilderCore");

        private static Type LegacyOperation(string name) => Type.GetType("ProBuilder.MeshOperations.pb_" + name + ", ProBuilderMeshOps");

        // Several 3.x commands return their edited elements through an out parameter and report status separately.
        private static object InvokeLegacyEdit(Type type, string name, Type[] signature, object[] arguments, int outputIndex, Component mesh, string undoName)
        {
            MethodInfo method = type?.GetMethod(name, BindingFlags.Static | BindingFlags.Public, null, signature, null);
            if (method == null || !method.GetParameters()[outputIndex].IsOut)
                throw new MissingMethodException($"The installed ProBuilder package does not expose the required {name} signature.");
            var statusField = method.ReturnType.GetField("status");
            if (method.ReturnType != typeof(bool) && statusField == null)
                throw new MissingMethodException($"The installed ProBuilder package does not expose the expected {name} result.");
            Undo.RegisterCompleteObjectUndo(mesh, undoName);
            object result = method.Invoke(null, arguments);
            if (result is bool succeeded ? !succeeded : statusField.GetValue(result)?.ToString() != "Success")
                throw new InvalidOperationException($"ProBuilder could not complete {name}.");
            return arguments[outputIndex];
        }

        internal static PropertyInfo PositionsProperty => _proBuilderMeshType.GetProperty(LegacyMesh ? "vertices" : "positions");
        internal static PropertyInfo IndicesProperty => _faceType.GetProperty(LegacyMesh ? "indices" : "indexes");
        internal static PropertyInfo SharedProperty => _proBuilderMeshType.GetProperty(LegacyMesh ? "sharedIndices" : "sharedVertices");

        internal static System.Collections.IEnumerable SharedMembers(object group) =>
            (LegacyMesh ? group?.GetType().GetField("array")?.GetValue(group) : group) as System.Collections.IEnumerable;

        private static bool EnsureProBuilder()
        {
            if (_typesResolved)
                return _proBuilderAvailable;
            _typesResolved = true;

            _proBuilderMeshType = InstalledMeshType;
            if (_proBuilderMeshType == null)
            {
                _proBuilderAvailable = false;
                return false;
            }

            _shapeGeneratorType = Type.GetType("UnityEngine.ProBuilder.ShapeGenerator, Unity.ProBuilder");
            _shapeTypeEnum = Type.GetType("UnityEngine.ProBuilder.ShapeType, Unity.ProBuilder");
            _faceType = Type.GetType("UnityEngine.ProBuilder.Face, Unity.ProBuilder");
            _edgeType = Type.GetType("UnityEngine.ProBuilder.Edge, Unity.ProBuilder");

            // MeshOperations
            _extrudeElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.ExtrudeElements, Unity.ProBuilder");
            _extrudeMethodEnum = Type.GetType("UnityEngine.ProBuilder.ExtrudeMethod, Unity.ProBuilder");
            _bevelType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.Bevel, Unity.ProBuilder");
            _deleteElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.DeleteElements, Unity.ProBuilder");
            _appendElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.AppendElements, Unity.ProBuilder");
            _connectElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.ConnectElements, Unity.ProBuilder");
            _mergeElementsType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.MergeElements, Unity.ProBuilder");
            _combineMeshesType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.CombineMeshes, Unity.ProBuilder");
            _surfaceTopologyType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.SurfaceTopology, Unity.ProBuilder");
            _vertexEditingType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.VertexEditing, Unity.ProBuilder");
            _elementSelectionType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.ElementSelection, Unity.ProBuilder");

            // Enums & structs
            _pivotLocationType = Type.GetType("UnityEngine.ProBuilder.PivotLocation, Unity.ProBuilder");
            _axisEnum = Type.GetType("UnityEngine.ProBuilder.Axis, Unity.ProBuilder");

            // Editor utilities
            _editorMeshUtilityType = Type.GetType("UnityEditor.ProBuilder.EditorMeshUtility, Unity.ProBuilder.Editor");
            _meshImporterType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshImporter, Unity.ProBuilder");
            _smoothingType = Type.GetType("UnityEngine.ProBuilder.Smoothing, Unity.ProBuilder");
            _meshValidationType = Type.GetType("UnityEngine.ProBuilder.MeshOperations.MeshValidation, Unity.ProBuilder") ?? _deleteElementsType;

            if (LegacyMesh)
            {
                Type Core(string name) => _proBuilderMeshType.Assembly.GetType("ProBuilder.Core." + name);
                _shapeGeneratorType = Core("pb_ShapeGenerator");
                _shapeTypeEnum = Core("pb_ShapeType");
                _faceType = Core("pb_Face");
                _edgeType = Core("pb_Edge");
                _axisEnum = Core("Axis");
                _extrudeMethodEnum = Core("ExtrudeMethod");
                _smoothingType = Core("pb_Smoothing");
                _extrudeElementsType = LegacyOperation("Extrude");
                _deleteElementsType = LegacyOperation("AppendDelete");
                _appendElementsType = LegacyOperation("AppendPolygon");
                _vertexEditingType = LegacyOperation("VertexOps");
                _mergeElementsType = LegacyOperation("MergeFaces");
                _elementSelectionType = LegacyOperation("GrowShrink");
                _connectElementsType = LegacyOperation("ConnectEdges");
                _bevelType = LegacyOperation("Bevel");
                _meshValidationType = LegacyOperation("TriangleOps");
                _meshImporterType = LegacyOperation("MeshImporter");
            }

            _proBuilderAvailable = true;
            return true;
        }

        [ThreadStatic]
        private static List<Component> observationTargets;

        [ThreadStatic]
        private static bool observationTruncated;

        public static object HandleCommand(JObject @params)
        {
            var previous = observationTargets;
            bool previousTruncated = observationTruncated;
            string action = @params?["action"]?.ToString()?.ToLowerInvariant();
            observationTargets = new[] { "ping", "get_mesh_info", "get_topology", "select_faces", "validate_mesh" }.Contains(action)
                ? null
                : new List<Component>();
            observationTruncated = false;
            try
            {
                object result = HandleCommandCore(@params);
                if (observationTargets == null || observationTargets.Count == 0)
                    return result;
                var reports = new JArray();
                var findings = new JArray();
                bool complete = !observationTruncated;
                foreach (Component target in observationTargets)
                {
                    JObject report = ProBuilderMeshUtils.Observe(target);
                    reports.Add(report);
                    complete &= (bool)report["complete"];
                    foreach (JToken finding in (JArray)report["findings"])
                        if (findings.Count < PostEditVerification.MaxFindings)
                            findings.Add(finding.DeepClone());
                }
                return PostEditVerification.Attach(result, PostEditVerification.Summary("exact_changed_probuilder_meshes; max16", reports, findings, complete));
            }
            finally
            {
                observationTargets = previous;
                observationTruncated = previousTruncated;
            }
        }

        private static void CaptureObservation(Component target)
        {
            if (observationTargets == null || observationTargets.Any(value => ReferenceEquals(value, target)))
                return;
            if (observationTargets.Count == 16)
            {
                observationTruncated = true;
                return;
            }
            observationTargets.Add(target);
        }

        private static object HandleCommandCore(JObject @params)
        {
            var p = new ToolParams(@params);
            string action = p.Get("action");
            if (string.IsNullOrEmpty(action))
                return new ErrorResponse("Action is required");

            // Reject unknown actions before resolving optional package types.
            Func<JObject, object> handler = action.ToLowerInvariant() switch
            {
                "ping" => _ => new SuccessResponse("ProBuilder tool is available", new { tool = "manage_probuilder" }),
                "create_shape" => CreateShape,
                "create_poly_shape" => CreatePolyShape,
                "extrude_faces" => ExtrudeFaces,
                "extrude_edges" => ExtrudeEdges,
                "bevel_edges" => BevelEdges,
                "subdivide" => Subdivide,
                "delete_faces" => DeleteFaces,
                "bridge_edges" => BridgeEdges,
                "connect_elements" => ConnectElements,
                "detach_faces" => DetachFaces,
                "flip_normals" => FlipNormals,
                "merge_faces" => MergeFaces,
                "combine_meshes" => CombineMeshes,
                "merge_objects" => MergeObjects,
                "duplicate_and_flip" => DuplicateAndFlip,
                "create_polygon" => CreatePolygon,
                "merge_vertices" => MergeVertices,
                "weld_vertices" => WeldVertices,
                "split_vertices" => SplitVertices,
                "move_vertices" => MoveVertices,
                "insert_vertex" => InsertVertex,
                "append_vertices_to_edge" => AppendVerticesToEdge,
                "select_faces" => SelectFaces,
                "set_face_material" => SetFaceMaterial,
                "set_face_color" => SetFaceColor,
                "set_face_uvs" => SetFaceUVs,
                "get_mesh_info" => GetMeshInfo,
                "get_topology" => ProBuilderTopology.GetTopology,
                "convert_to_probuilder" => ConvertToProBuilder,
                "set_smoothing" => ProBuilderSmoothing.SetSmoothing,
                "auto_smooth" => ProBuilderSmoothing.AutoSmooth,
                "center_pivot" => ProBuilderMeshUtils.CenterPivot,
                "freeze_transform" => ProBuilderMeshUtils.FreezeTransform,
                "set_pivot" => ProBuilderMeshUtils.SetPivot,
                "validate_mesh" => ProBuilderMeshUtils.ValidateMesh,
                "repair_mesh" => ProBuilderMeshUtils.RepairMesh,
                _ => null,
            };
            if (handler == null)
                return new ErrorResponse($"Unknown action: {action}");
            if (!EnsureProBuilder())
                return new ErrorResponse("ProBuilder package is not installed. Install com.unity.probuilder via Package Manager.");

            try
            {
                if (new[] { "center_pivot", "set_pivot", "freeze_transform" }.Contains(action.ToLowerInvariant()) && !ProBuilderMeshUtils.CanSetPositions())
                    return new ErrorResponse("The installed ProBuilder package cannot write vertex positions.");
                if (observationTargets != null && (RebuildMethod("ToMesh") == null || RebuildMethod("Refresh") == null))
                    return new ErrorResponse("The installed ProBuilder package cannot rebuild the edited mesh.");
                if (observationTargets != null && LegacyMesh)
                {
                    // Some 3.x binaries call removed Unity render-pipeline APIs while rebuilding faces.
                    // Resolve the package's default material before a native generator can allocate a GameObject.
                    var material = _proBuilderMeshType.Assembly.GetType("ProBuilder.Core.pb_Material")?.GetProperty("DefaultMaterial");
                    material?.GetValue(null);
                }
                object guardError = ProBuilderTopology.CheckGuard(action.ToLowerInvariant(), @params);
                if (guardError != null)
                    return guardError;
                return handler(@params);
            }
            catch (Exception ex)
            {
                var cause = ex is TargetInvocationException ? ex.GetBaseException() : ex;
                return new ErrorResponse(cause.Message, new { stackTrace = cause.StackTrace });
            }
        }

        // =====================================================================
        // Helpers
        // =====================================================================

        internal static GameObject FindTarget(JObject @params)
        {
            return GameObjectLookup.FindMutationTarget(@params["target"], @params["searchMethod"]?.ToString());
        }

        // Each listed target must resolve to a distinct object; a repeated or ambiguous entry
        // would otherwise be counted twice while the second object is silently left out.
        private static GameObject ResolveListedTarget(string targetStr, HashSet<int> seen)
        {
            var go = GameObjectLookup.FindMutationTarget(targetStr, null);
            if (go != null && !seen.Add(go.GetInstanceIDCompat()))
                throw new ArgumentException($"Target '{targetStr}' resolves to a GameObject already listed.");
            return go;
        }

        private static Component GetProBuilderMesh(GameObject go)
        {
            return go.GetComponent(_proBuilderMeshType);
        }

        internal static Component RequireProBuilderMesh(JObject @params)
        {
            var go = FindTarget(@params);
            if (go == null)
                throw new Exception("Target GameObject not found.");
            var pbMesh = GetProBuilderMesh(go);
            if (pbMesh == null)
                throw new Exception($"GameObject '{go.name}' does not have a ProBuilderMesh component.");
            CaptureObservation(pbMesh);
            return pbMesh;
        }

        private static MethodInfo RebuildMethod(string name) =>
            _proBuilderMeshType?.GetMethod(name, Type.EmptyTypes)
            ?? _proBuilderMeshType
                ?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == name && m.GetParameters().All(p => p.HasDefaultValue));

        internal static void RefreshMesh(Component pbMesh)
        {
            CaptureObservation(pbMesh);
            // ToMesh and Refresh have optional parameters (MeshTopology, RefreshMask) —
            // Type.EmptyTypes won't find them. Use name-only lookup with default args.
            var toMeshMethod = RebuildMethod("ToMesh");
            toMeshMethod.Invoke(
                pbMesh,
                toMeshMethod.GetParameters().Length > 0 ? toMeshMethod.GetParameters().Select(parameter => parameter.DefaultValue).ToArray() : null
            );

            var refreshMethod = RebuildMethod("Refresh");
            refreshMethod.Invoke(
                pbMesh,
                refreshMethod.GetParameters().Length > 0 ? refreshMethod.GetParameters().Select(parameter => parameter.DefaultValue).ToArray() : null
            );

            if (_editorMeshUtilityType != null)
            {
                var optimizeMethod = _editorMeshUtilityType.GetMethod(
                    "Optimize",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { _proBuilderMeshType },
                    null
                );
                optimizeMethod?.Invoke(null, new object[] { pbMesh });
            }
        }

        internal static object GetFacesArray(Component pbMesh)
        {
            var facesProperty = _proBuilderMeshType.GetProperty("faces");
            return facesProperty?.GetValue(pbMesh);
        }

        internal static Array GetFacesByIndices(Component pbMesh, JToken faceIndicesToken)
        {
            var allFaces = GetFacesArray(pbMesh);
            if (allFaces == null)
                throw new Exception("Could not read faces from ProBuilderMesh.");

            var facesList = (System.Collections.IList)allFaces;

            if (faceIndicesToken == null)
            {
                // Return all faces when no indices specified
                var allResult = Array.CreateInstance(_faceType, facesList.Count);
                for (int i = 0; i < facesList.Count; i++)
                    allResult.SetValue(facesList[i], i);
                return allResult;
            }

            if (faceIndicesToken.Type == JTokenType.Null)
                throw new ArgumentException("faceIndices must be an array.");

            var indices = PropertyConversion.ConvertTo<int[]>(faceIndicesToken);
            var result = Array.CreateInstance(_faceType, indices.Length);
            for (int i = 0; i < indices.Length; i++)
            {
                if (indices[i] < 0 || indices[i] >= facesList.Count)
                    throw new Exception($"Face index {indices[i]} out of range (0-{facesList.Count - 1}).");
                result.SetValue(facesList[indices[i]], i);
            }
            return result;
        }

        internal static JObject ExtractProperties(JObject @params, params string[] allowed)
        {
            JToken token = @params["properties"];
            JObject props = token switch
            {
                null => @params,
                JObject values => values,
                { Type: JTokenType.Null } => @params,
                { Type: JTokenType.String } => TransportJson.ParseObject(token.Value<string>()),
                _ => throw new ArgumentException("'properties' must be a JSON object."),
            };
            if (allowed.Length > 0)
                CheckProperties(@params, props, allowed);
            return props;
        }

        private static void CheckProperties(JObject request, JObject props, params string[] allowed)
        {
            var keys = allowed.Concat(new[] { "mesh_revision", "meshRevision" });
            if (ReferenceEquals(request, props))
                keys = keys.Concat(new[] { "action", "target", "searchMethod", "search_method", "properties" });
            ToolParams.CheckKeys(props, request["action"]?.ToString() ?? "ProBuilder", keys.ToArray());
        }

        private static Vector3 ParseVector3(JToken token)
        {
            return VectorParsing.ParseVector3OrDefault(token);
        }

        internal static int GetFaceCount(Component pbMesh)
        {
            var faceCount = _proBuilderMeshType.GetProperty("faceCount");
            return faceCount != null ? (int)faceCount.GetValue(pbMesh) : -1;
        }

        internal static int GetVertexCount(Component pbMesh)
        {
            var vertexCount = _proBuilderMeshType.GetProperty("vertexCount");
            return vertexCount != null ? (int)vertexCount.GetValue(pbMesh) : -1;
        }

        private static object GetPivotCenter()
        {
            if (_pivotLocationType == null)
                return null;
            // PivotLocation.Center = 0
            return Enum.ToObject(_pivotLocationType, 0);
        }

        private static Component InvokeGenerator(string methodName, Type[] paramTypes, object[] args)
        {
            if (_shapeGeneratorType == null)
                return null;
            if (LegacyMesh)
            {
                methodName = methodName.Substring("Generate".Length) + "Generator";
                paramTypes = paramTypes.Skip(1).ToArray();
                args = args.Skip(1).ToArray();
            }
            var method = _shapeGeneratorType.GetMethod(methodName, BindingFlags.Static | BindingFlags.Public, null, paramTypes, null);
            if (method == null)
                throw new MissingMethodException($"The installed ProBuilder package does not provide {methodName} with the requested dimensions.");
            // All generator arguments have been parsed before entering this boundary.
            Undo.IncrementCurrentGroup();
            return method.Invoke(null, args) as Component;
        }

        // =====================================================================
        // Edge Helpers
        // =====================================================================

        private static int GetEdgeVertexA(object edge)
        {
            var f = _edgeType.GetField(LegacyMesh ? "x" : "a");
            if (f != null)
                return (int)f.GetValue(edge);
            var p = _edgeType.GetProperty("a");
            return p != null ? (int)p.GetValue(edge) : -1;
        }

        private static int GetEdgeVertexB(object edge)
        {
            var f = _edgeType.GetField(LegacyMesh ? "y" : "b");
            if (f != null)
                return (int)f.GetValue(edge);
            var p = _edgeType.GetProperty("b");
            return p != null ? (int)p.GetValue(edge) : -1;
        }

        private static object CreateEdge(int a, int b)
        {
            var ctor = _edgeType.GetConstructor(new[] { typeof(int), typeof(int) });
            return ctor?.Invoke(new object[] { a, b });
        }

        /// <summary>
        /// Create a typed List&lt;Face&gt; from a Face[] array for reflection calls
        /// that require IEnumerable&lt;Face&gt;.
        /// </summary>
        private static System.Collections.IList ToTypedFaceList(Array faces)
        {
            var faceListType = typeof(List<>).MakeGenericType(_faceType);
            var faceList = Activator.CreateInstance(faceListType) as System.Collections.IList;
            foreach (var f in faces)
                faceList.Add(f);
            return faceList;
        }

        /// <summary>
        /// Collect unique (deduplicated) edges from the mesh.
        /// Edges shared between faces appear only once.
        /// </summary>
        internal static List<object> CollectUniqueEdges(Component pbMesh)
        {
            return CollectUniqueEdgesFromFaces(pbMesh, (System.Collections.IList)GetFacesArray(pbMesh));
        }

        private static List<object> CollectUniqueEdgesFromFaces(Component pbMesh, System.Collections.IList allFaces)
        {
            var uniqueEdges = new List<object>();
            var edgeSet = new HashSet<(int, int)>();
            var edgesProp = _faceType.GetProperty("edges");

            // Build shared vertex lookup so edges on different faces with different
            // vertex indices but the same spatial position are correctly deduplicated.
            var sharedLookup = BuildSharedVertexLookup(pbMesh);

            if (allFaces != null && edgesProp != null)
            {
                foreach (var face in allFaces)
                {
                    var faceEdges = edgesProp.GetValue(face) as System.Collections.IList;
                    if (faceEdges == null)
                        continue;
                    foreach (var edge in faceEdges)
                    {
                        int a = GetEdgeVertexA(edge);
                        int b = GetEdgeVertexB(edge);
                        int sa = sharedLookup != null && sharedLookup.ContainsKey(a) ? sharedLookup[a] : a;
                        int sb = sharedLookup != null && sharedLookup.ContainsKey(b) ? sharedLookup[b] : b;
                        var key = (Math.Min(sa, sb), Math.Max(sa, sb));
                        if (edgeSet.Add(key))
                            uniqueEdges.Add(edge);
                    }
                }
            }
            return uniqueEdges;
        }

        private static Dictionary<int, int> BuildSharedVertexLookup(Component pbMesh)
        {
            var sharedVerticesProp = SharedProperty;
            var sharedVertices = sharedVerticesProp?.GetValue(pbMesh) as System.Collections.IList;
            if (sharedVertices == null)
                return null;

            var lookup = new Dictionary<int, int>();
            for (int groupIdx = 0; groupIdx < sharedVertices.Count; groupIdx++)
            {
                var group = SharedMembers(sharedVertices[groupIdx]);
                if (group == null)
                    continue;
                foreach (object vertIdx in group)
                    lookup[(int)vertIdx] = groupIdx;
            }
            return lookup;
        }

        /// <summary>
        /// Resolve edges from parameters. Supports:
        /// - "edgeIndices" / "edge_indices": flat array of indices into unique edge list
        /// - "edges": array of {a, b} vertex pair objects
        /// Returns a typed Edge[] array suitable for reflection calls.
        /// </summary>
        private static Array ResolveEdges(Component pbMesh, JObject props, out int count)
        {
            var edgeIndicesToken = props["edgeIndices"] ?? props["edge_indices"];
            var edgePairsToken = props["edges"];

            var edgeList = new List<object>();

            if (edgePairsToken != null && edgePairsToken.Type == JTokenType.Array)
            {
                // Edge specification by vertex pairs: [{a: 0, b: 1}, ...]
                int vertexCount = GetVertexCount(pbMesh);
                foreach (var pair in edgePairsToken)
                {
                    if (!(pair is JObject edgePair) || edgePair["a"] == null || edgePair["b"] == null)
                        throw new ArgumentException("Each edge must specify integer vertices a and b.");

                    int a = ParseEdgeVertex(edgePair["a"]);
                    int b = ParseEdgeVertex(edgePair["b"]);
                    if (a < 0 || a >= vertexCount || b < 0 || b >= vertexCount)
                        throw new ArgumentException($"Edge vertices ({a}, {b}) out of range (0-{vertexCount - 1}).");
                    edgeList.Add(CreateEdge(a, b));
                }
            }
            else if (edgeIndicesToken != null)
            {
                // Edge specification by index into unique edges
                var allEdges = CollectUniqueEdges(pbMesh);
                var edgeIndices = PropertyConversion.ConvertTo<int[]>(edgeIndicesToken);
                foreach (int idx in edgeIndices)
                {
                    if (idx < 0 || idx >= allEdges.Count)
                        throw new Exception($"Edge index {idx} out of range (0-{allEdges.Count - 1}).");
                    edgeList.Add(allEdges[idx]);
                }
            }
            else
            {
                throw new Exception("edgeIndices or edges parameter is required.");
            }

            count = edgeList.Count;
            var edgeArray = Array.CreateInstance(_edgeType, edgeList.Count);
            for (int i = 0; i < edgeList.Count; i++)
                edgeArray.SetValue(edgeList[i], i);
            return edgeArray;
        }

        private static int ParseEdgeVertex(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null)
                throw new ArgumentException("Edge vertices a and b must be non-null integers.");
            return token.ReadScalar<int>();
        }

        private static object ParseBoundedEdge(Component mesh, JToken token)
        {
            if (!(token is JObject pair) || pair["a"] == null || pair["b"] == null)
                throw new ArgumentException("Edge must specify integer vertices a and b.");
            int a = ParseEdgeVertex(pair["a"]);
            int b = ParseEdgeVertex(pair["b"]);
            int count = GetVertexCount(mesh);
            if (a < 0 || b < 0 || a >= count || b >= count)
                throw new ArgumentException($"Edge vertices ({a}, {b}) out of range (0-{count - 1}).");
            return CreateEdge(a, b);
        }

        private static string ValidateVertexIndices(Component mesh, int[] indices, bool requireNonempty = false)
        {
            if (indices == null)
                return "vertexIndices must be an array, not null.";
            if (requireNonempty && indices.Length == 0)
                return "At least one vertex index is required for merging.";
            int count = GetVertexCount(mesh);
            foreach (int index in indices)
                if (index < 0 || index >= count)
                    return $"Vertex index {index} out of range (0-{count - 1}).";
            return null;
        }

        /// <summary>
        /// Create a typed List&lt;Edge&gt; from an Edge[] array for APIs that require IList&lt;Edge&gt;.
        /// </summary>
        private static System.Collections.IList ToTypedEdgeList(Array edgeArray)
        {
            var edgeListType = typeof(List<>).MakeGenericType(_edgeType);
            var typedList = Activator.CreateInstance(edgeListType) as System.Collections.IList;
            foreach (var e in edgeArray)
                typedList.Add(e);
            return typedList;
        }

        // =====================================================================
        // Shape Creation
        // =====================================================================

        private static object CreateShape(JObject @params)
        {
            var props = ExtractProperties(@params);
            string shapeTypeStr = props["shapeType"]?.ToString() ?? props["shape_type"]?.ToString();
            if (string.IsNullOrEmpty(shapeTypeStr))
                return new ErrorResponse("shapeType parameter is required.");

            string[] options = shapeTypeStr.ToUpperInvariant() switch
            {
                "CUBE" or "PRISM" => new[] { "size", "width", "height", "depth" },
                "CYLINDER" => new[] { "radius", "size", "height", "axisDivisions", "axis_divisions", "segments", "heightCuts", "height_cuts", "smoothing" },
                "CONE" => new[] { "radius", "size", "height", "subdivAxis", "subdiv_axis", "segments" },
                "SPHERE" => new[] { "radius", "size", "subdivisions" },
                "TORUS" => new[]
                {
                    "size",
                    "radius",
                    "rows",
                    "columns",
                    "innerRadius",
                    "inner_radius",
                    "tubeRadius",
                    "tube_radius",
                    "outerRadius",
                    "outer_radius",
                    "ringRadius",
                    "ring_radius",
                    "smooth",
                    "horizontalCircumference",
                    "horizontal_circumference",
                    "verticalCircumference",
                    "vertical_circumference",
                },
                "PIPE" => new[] { "radius", "size", "height", "thickness", "subdivAxis", "subdiv_axis", "segments", "subdivHeight", "subdiv_height" },
                "PLANE" => new[] { "size", "width", "height", "depth", "widthCuts", "width_cuts", "heightCuts", "height_cuts", "axis" },
                "STAIR" => new[] { "size", "width", "height", "depth", "steps", "buildSides", "build_sides" },
                "CURVEDSTAIR" => new[]
                {
                    "size",
                    "width",
                    "height",
                    "radius",
                    "innerRadius",
                    "inner_radius",
                    "circumference",
                    "steps",
                    "buildSides",
                    "build_sides",
                },
                "ARCH" => new[]
                {
                    "size",
                    "angle",
                    "radius",
                    "width",
                    "depth",
                    "radialCuts",
                    "radial_cuts",
                    "insideFaces",
                    "inside_faces",
                    "outsideFaces",
                    "outside_faces",
                    "frontFaces",
                    "front_faces",
                    "backFaces",
                    "back_faces",
                    "endCaps",
                    "end_caps",
                },
                "DOOR" => new[] { "size", "width", "height", "depth", "ledgeHeight", "ledge_height", "legWidth", "leg_width" },
                _ => Array.Empty<string>(),
            };
            CheckProperties(@params, props, options.Concat(new[] { "shapeType", "shape_type", "name", "position", "rotation" }).ToArray());
            if (_shapeGeneratorType == null || _shapeTypeEnum == null)
                return new ErrorResponse("ShapeGenerator or ShapeType not found in ProBuilder assembly.");

            Vector3? position = props["position"] != null ? ParseVector3(props["position"]) : (Vector3?)null;
            Vector3? rotation = props["rotation"] != null ? ParseVector3(props["rotation"]) : (Vector3?)null;

            int originalUndoGroup = Undo.GetCurrentGroup();

            Component pbMesh = null;
            var pivot = GetPivotCenter();

            // Try shape-specific generators with real dimension parameters
            if (pivot != null || LegacyMesh)
                pbMesh = CreateShapeViaGenerator(shapeTypeStr, props, pivot);

            // The generic factory accepts no dimensions or shape-specific settings.
            if (pbMesh == null)
            {
                if (props.Properties().Any(p => !new[] { "shapeType", "shape_type", "name", "position", "rotation", "action" }.Contains(p.Name)))
                    return new ErrorResponse($"The installed ProBuilder package cannot generate '{shapeTypeStr}' with the requested settings.");
                pbMesh = CreateShapeGeneric(shapeTypeStr, Undo.GetCurrentGroup() == originalUndoGroup);
            }

            if (pbMesh == null)
                return new ErrorResponse($"Failed to create ProBuilder shape '{shapeTypeStr}'.");

            var go = pbMesh.gameObject;
            bool completed = false;
            try
            {
                MCPForUnity.Editor.Helpers.SceneEditing.ParentInCurrentStage(go);
                Undo.RegisterCreatedObjectUndo(go, $"Create ProBuilder {shapeTypeStr}");

                // Apply name
                string name = props["name"]?.ToString();
                if (!string.IsNullOrEmpty(name))
                    go.name = name;

                // Apply position
                if (position.HasValue)
                    go.transform.position = position.Value;

                // Apply rotation
                if (rotation.HasValue)
                    go.transform.eulerAngles = rotation.Value;

                RefreshMesh(pbMesh);

                var response = new SuccessResponse(
                    $"Created ProBuilder {shapeTypeStr}: {go.name}",
                    new
                    {
                        gameObjectName = go.name,
                        instanceId = go.GetInstanceIDCompat(),
                        shapeType = shapeTypeStr,
                        faceCount = GetFaceCount(pbMesh),
                        vertexCount = GetVertexCount(pbMesh),
                    }
                );
                completed = true;
                return response;
            }
            finally
            {
                if (!completed && go != null)
                    UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static Component CreateShapeViaGenerator(string shapeType, JObject props, object pivot)
        {
            float size = props["size"]?.ReadScalar<float?>() ?? 0;
            float width = props["width"]?.ReadScalar<float?>() ?? 0;
            float height = props["height"]?.ReadScalar<float?>() ?? 0;
            float depth = props["depth"]?.ReadScalar<float?>() ?? 0;
            float radius = props["radius"]?.ReadScalar<float?>() ?? 0;

            switch (shapeType.ToUpperInvariant())
            {
                case "CUBE":
                {
                    float w = width > 0 ? width : (size > 0 ? size : 1f);
                    float h = height > 0 ? height : (size > 0 ? size : 1f);
                    float d = depth > 0 ? depth : (size > 0 ? size : 1f);
                    return InvokeGenerator("GenerateCube", new[] { _pivotLocationType, typeof(Vector3) }, new object[] { pivot, new Vector3(w, h, d) });
                }

                case "PRISM":
                {
                    float w = width > 0 ? width : (size > 0 ? size : 1f);
                    float h = height > 0 ? height : (size > 0 ? size : 1f);
                    float d = depth > 0 ? depth : (size > 0 ? size : 1f);
                    return InvokeGenerator("GeneratePrism", new[] { _pivotLocationType, typeof(Vector3) }, new object[] { pivot, new Vector3(w, h, d) });
                }

                case "CYLINDER":
                {
                    float r = radius > 0 ? radius : (size > 0 ? size / 2f : 0.5f);
                    float h = height > 0 ? height : (size > 0 ? size : 2f);
                    int axisDivisions = props["axisDivisions"]?.ReadScalar<int?>()
                        ?? props["axis_divisions"]?.ReadScalar<int?>()
                        ?? props["segments"]?.ReadScalar<int?>()
                        ?? 24;
                    int heightCuts = props["heightCuts"]?.ReadScalar<int?>() ?? props["height_cuts"]?.ReadScalar<int?>() ?? 0;
                    int smoothing = props["smoothing"]?.ReadScalar<int?>() ?? -1;
                    return InvokeGenerator(
                        "GenerateCylinder",
                        new[] { _pivotLocationType, typeof(int), typeof(float), typeof(float), typeof(int), typeof(int) },
                        new object[] { pivot, axisDivisions, r, h, heightCuts, smoothing }
                    );
                }

                case "CONE":
                {
                    float r = radius > 0 ? radius : (size > 0 ? size / 2f : 0.5f);
                    float h = height > 0 ? height : (size > 0 ? size : 1f);
                    int subdivAxis = props["subdivAxis"]?.ReadScalar<int?>()
                        ?? props["subdiv_axis"]?.ReadScalar<int?>()
                        ?? props["segments"]?.ReadScalar<int?>()
                        ?? 6;
                    return InvokeGenerator(
                        "GenerateCone",
                        new[] { _pivotLocationType, typeof(float), typeof(float), typeof(int) },
                        new object[] { pivot, r, h, subdivAxis }
                    );
                }

                case "SPHERE":
                {
                    float r = radius > 0 ? radius : (size > 0 ? size / 2f : 0.5f);
                    int subdivisions = props["subdivisions"]?.ReadScalar<int?>() ?? 2;
                    return InvokeGenerator(
                        "GenerateIcosahedron",
                        new[] { _pivotLocationType, typeof(float), typeof(int), typeof(bool), typeof(bool) },
                        new object[] { pivot, r, subdivisions, true, false }
                    );
                }

                case "TORUS":
                {
                    int rows = props["rows"]?.ReadScalar<int?>() ?? 8;
                    int columns = props["columns"]?.ReadScalar<int?>() ?? 16;
                    // ProBuilder convention: innerRadius = ring radius (major), outerRadius = tube radius (minor).
                    // Our API uses the intuitive naming: outerRadius = ring, innerRadius = tube.
                    // So we swap when passing to ProBuilder's GenerateTorus.
                    float tubeRadius = props["innerRadius"]?.ReadScalar<float?>()
                        ?? props["inner_radius"]?.ReadScalar<float?>()
                        ?? props["tubeRadius"]?.ReadScalar<float?>()
                        ?? props["tube_radius"]?.ReadScalar<float?>()
                        ?? (radius > 0 ? radius * 0.1f : 0.1f);
                    float ringRadius = props["outerRadius"]?.ReadScalar<float?>()
                        ?? props["outer_radius"]?.ReadScalar<float?>()
                        ?? props["ringRadius"]?.ReadScalar<float?>()
                        ?? props["ring_radius"]?.ReadScalar<float?>()
                        ?? (radius > 0 ? radius : (size > 0 ? size / 2f : 0.5f));
                    bool smooth = props["smooth"]?.ReadScalar<bool?>() ?? true;
                    float hCirc = props["horizontalCircumference"]?.ReadScalar<float?>() ?? props["horizontal_circumference"]?.ReadScalar<float?>() ?? 360f;
                    float vCirc = props["verticalCircumference"]?.ReadScalar<float?>() ?? props["vertical_circumference"]?.ReadScalar<float?>() ?? 360f;
                    return InvokeGenerator(
                        "GenerateTorus",
                        new[]
                        {
                            _pivotLocationType,
                            typeof(int),
                            typeof(int),
                            typeof(float),
                            typeof(float),
                            typeof(bool),
                            typeof(float),
                            typeof(float),
                            typeof(bool),
                        },
                        new object[] { pivot, rows, columns, ringRadius, tubeRadius, smooth, hCirc, vCirc, false }
                    );
                }

                case "PIPE":
                {
                    float r = radius > 0 ? radius : (size > 0 ? size / 2f : 1f);
                    float h = height > 0 ? height : (size > 0 ? size : 2f);
                    float thickness = props["thickness"]?.ReadScalar<float?>() ?? 0.2f;
                    int subdivAxis = props["subdivAxis"]?.ReadScalar<int?>()
                        ?? props["subdiv_axis"]?.ReadScalar<int?>()
                        ?? props["segments"]?.ReadScalar<int?>()
                        ?? 6;
                    int subdivHeight = props["subdivHeight"]?.ReadScalar<int?>() ?? props["subdiv_height"]?.ReadScalar<int?>() ?? 1;
                    return InvokeGenerator(
                        "GeneratePipe",
                        new[] { _pivotLocationType, typeof(float), typeof(float), typeof(float), typeof(int), typeof(int) },
                        new object[] { pivot, r, h, thickness, subdivAxis, subdivHeight }
                    );
                }

                case "PLANE":
                {
                    float w = width > 0 ? width : (size > 0 ? size : 1f);
                    float h = height > 0 ? height : (depth > 0 ? depth : (size > 0 ? size : 1f));
                    int widthCuts = props["widthCuts"]?.ReadScalar<int?>() ?? props["width_cuts"]?.ReadScalar<int?>() ?? 0;
                    int heightCuts = props["heightCuts"]?.ReadScalar<int?>() ?? props["height_cuts"]?.ReadScalar<int?>() ?? 0;
                    // Axis enum: default Y-up (2)
                    if (_axisEnum != null)
                    {
                        int axisVal = props["axis"]?.ReadScalar<int?>() ?? 2;
                        var axisObj = Enum.ToObject(_axisEnum, axisVal);
                        return InvokeGenerator(
                            "GeneratePlane",
                            new[] { _pivotLocationType, typeof(float), typeof(float), typeof(int), typeof(int), _axisEnum },
                            new object[] { pivot, w, h, widthCuts, heightCuts, axisObj }
                        );
                    }
                    return InvokeGenerator(
                        "GeneratePlane",
                        new[] { _pivotLocationType, typeof(float), typeof(float), typeof(int), typeof(int) },
                        new object[] { pivot, w, h, widthCuts, heightCuts }
                    );
                }

                case "STAIR":
                {
                    float w = width > 0 ? width : (size > 0 ? size : 2f);
                    float h = height > 0 ? height : (size > 0 ? size : 2.5f);
                    float d = depth > 0 ? depth : (size > 0 ? size : 4f);
                    int steps = props["steps"]?.ReadScalar<int?>() ?? 10;
                    bool buildSides = props["buildSides"]?.ReadScalar<bool?>() ?? props["build_sides"]?.ReadScalar<bool?>() ?? true;
                    return InvokeGenerator(
                        "GenerateStair",
                        new[] { _pivotLocationType, typeof(Vector3), typeof(int), typeof(bool) },
                        new object[] { pivot, new Vector3(w, h, d), steps, buildSides }
                    );
                }

                case "CURVEDSTAIR":
                {
                    float stairWidth = width > 0 ? width : (size > 0 ? size : 2f);
                    float h = height > 0 ? height : (size > 0 ? size : 2.5f);
                    float innerR = props["innerRadius"]?.ReadScalar<float?>() ?? props["inner_radius"]?.ReadScalar<float?>() ?? (radius > 0 ? radius : 2f);
                    float circumference = props["circumference"]?.ReadScalar<float?>() ?? 90f;
                    int steps = props["steps"]?.ReadScalar<int?>() ?? 10;
                    bool buildSides = props["buildSides"]?.ReadScalar<bool?>() ?? props["build_sides"]?.ReadScalar<bool?>() ?? true;
                    return InvokeGenerator(
                        "GenerateCurvedStair",
                        new[] { _pivotLocationType, typeof(float), typeof(float), typeof(float), typeof(float), typeof(int), typeof(bool) },
                        new object[] { pivot, stairWidth, h, innerR, circumference, steps, buildSides }
                    );
                }

                case "ARCH":
                {
                    float angle = props["angle"]?.ReadScalar<float?>() ?? 180f;
                    float r = radius > 0 ? radius : (size > 0 ? size / 2f : 2f);
                    float w = width > 0 ? width : 0.5f;
                    float d = depth > 0 ? depth : 0.5f;
                    int radialCuts = props["radialCuts"]?.ReadScalar<int?>() ?? props["radial_cuts"]?.ReadScalar<int?>() ?? 6;
                    bool insideFaces = props["insideFaces"]?.ReadScalar<bool?>() ?? props["inside_faces"]?.ReadScalar<bool?>() ?? true;
                    bool outsideFaces = props["outsideFaces"]?.ReadScalar<bool?>() ?? props["outside_faces"]?.ReadScalar<bool?>() ?? true;
                    bool frontFaces = props["frontFaces"]?.ReadScalar<bool?>() ?? props["front_faces"]?.ReadScalar<bool?>() ?? true;
                    bool backFaces = props["backFaces"]?.ReadScalar<bool?>() ?? props["back_faces"]?.ReadScalar<bool?>() ?? true;
                    bool endCaps = props["endCaps"]?.ReadScalar<bool?>() ?? props["end_caps"]?.ReadScalar<bool?>() ?? true;
                    return InvokeGenerator(
                        "GenerateArch",
                        new[]
                        {
                            _pivotLocationType,
                            typeof(float),
                            typeof(float),
                            typeof(float),
                            typeof(float),
                            typeof(int),
                            typeof(bool),
                            typeof(bool),
                            typeof(bool),
                            typeof(bool),
                            typeof(bool),
                        },
                        new object[] { pivot, angle, r, w, d, radialCuts, insideFaces, outsideFaces, frontFaces, backFaces, endCaps }
                    );
                }

                case "DOOR":
                {
                    float totalWidth = width > 0 ? width : (size > 0 ? size : 4f);
                    float totalHeight = height > 0 ? height : (size > 0 ? size : 4f);
                    float ledgeHeight = props["ledgeHeight"]?.ReadScalar<float?>() ?? props["ledge_height"]?.ReadScalar<float?>() ?? 0.1f;
                    float legWidth = props["legWidth"]?.ReadScalar<float?>() ?? props["leg_width"]?.ReadScalar<float?>() ?? 1f;
                    float d = depth > 0 ? depth : (size > 0 ? size : 0.5f);
                    return InvokeGenerator(
                        "GenerateDoor",
                        new[] { _pivotLocationType, typeof(float), typeof(float), typeof(float), typeof(float), typeof(float) },
                        new object[] { pivot, totalWidth, totalHeight, ledgeHeight, legWidth, d }
                    );
                }

                default:
                    return null;
            }
        }

        private static Component CreateShapeGeneric(string shapeTypeStr, bool startUndoGroup)
        {
            object shapeTypeValue;
            try
            {
                shapeTypeValue = Enum.Parse(_shapeTypeEnum, shapeTypeStr, true);
            }
            catch
            {
                var validTypes = string.Join(", ", Enum.GetNames(_shapeTypeEnum));
                throw new Exception($"Unknown shape type '{shapeTypeStr}'. Valid types: {validTypes}");
            }

            // Try CreateShape(ShapeType) first
            var createMethod = _shapeGeneratorType.GetMethod("CreateShape", BindingFlags.Static | BindingFlags.Public, null, new[] { _shapeTypeEnum }, null);

            object[] invokeArgs;
            if (createMethod != null)
            {
                invokeArgs = new[] { shapeTypeValue };
            }
            else if (_pivotLocationType != null)
            {
                createMethod = _shapeGeneratorType.GetMethod(
                    "CreateShape",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { _shapeTypeEnum, _pivotLocationType },
                    null
                );
                invokeArgs = new[] { shapeTypeValue, GetPivotCenter() };
            }
            else
            {
                return null;
            }

            if (createMethod == null)
                return null;
            if (startUndoGroup)
                Undo.IncrementCurrentGroup();
            return createMethod.Invoke(null, invokeArgs) as Component;
        }

        private static object CreatePolyShape(JObject @params)
        {
            var props = ExtractProperties(@params, "points", "extrudeHeight", "extrude_height", "flipNormals", "flip_normals", "name");
            var pointsToken = props["points"];
            if (pointsToken == null)
                return new ErrorResponse("points parameter is required.");

            var points = new List<Vector3>();
            foreach (var pt in pointsToken)
                points.Add(ParseVector3(pt));

            if (points.Count < 3)
                return new ErrorResponse("At least 3 points are required for a poly shape.");

            float extrudeHeight = props["extrudeHeight"]?.ReadScalar<float?>() ?? props["extrude_height"]?.ReadScalar<float?>() ?? 1f;
            bool flipNormals = props["flipNormals"]?.ReadScalar<bool?>() ?? props["flip_normals"]?.ReadScalar<bool?>() ?? false;

            if (_appendElementsType == null)
            {
                return new ErrorResponse("AppendElements type not found in ProBuilder assembly.");
            }

            var createFromPolygonMethod = _appendElementsType.GetMethod(
                "CreateShapeFromPolygon",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { _proBuilderMeshType, typeof(IList<Vector3>), typeof(float), typeof(bool) },
                null
            );

            if (createFromPolygonMethod == null)
            {
                return new ErrorResponse("CreateShapeFromPolygon method not found.");
            }

            var go = new GameObject("PolyShape");
            bool completed = false;
            try
            {
                MCPForUnity.Editor.Helpers.SceneEditing.ParentInCurrentStage(go);
                Undo.RegisterCreatedObjectUndo(go, "Create ProBuilder PolyShape");
                var pbMesh = go.AddComponent(_proBuilderMeshType);
                var result = createFromPolygonMethod.Invoke(null, new object[] { pbMesh, points, extrudeHeight, flipNormals });
                // ProBuilder ActionResult only considers Success a successful operation.
                // Retain compatibility with older APIs returning void.
                if (result != null)
                {
                    var status = result.GetType().GetProperty("status")?.GetValue(result) ?? result.GetType().GetField("status")?.GetValue(result);
                    if (status != null && status.ToString() != "Success")
                    {
                        var notification = result.GetType().GetProperty("notification")?.GetValue(result);
                        return new ErrorResponse($"Failed to create poly shape: {notification ?? status}");
                    }
                }

                string name = props["name"]?.ToString();
                if (!string.IsNullOrEmpty(name))
                    go.name = name;

                RefreshMesh(pbMesh);

                var response = new SuccessResponse(
                    $"Created poly shape: {go.name}",
                    new
                    {
                        gameObjectName = go.name,
                        instanceId = go.GetInstanceIDCompat(),
                        pointCount = points.Count,
                        extrudeHeight,
                        faceCount = GetFaceCount(pbMesh),
                        vertexCount = GetVertexCount(pbMesh),
                    }
                );
                completed = true;
                return response;
            }
            finally
            {
                if (!completed && go != null)
                    UnityEngine.Object.DestroyImmediate(go);
            }
        }

        // =====================================================================
        // Mesh Editing
        // =====================================================================

        private static object ExtrudeFaces(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices", "distance", "method");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);
            float distance = props["distance"]?.ReadScalar<float?>() ?? 0.5f;

            string methodStr = props["method"]?.ToString() ?? "FaceNormal";
            object extrudeMethod;
            try
            {
                extrudeMethod = Enum.Parse(_extrudeMethodEnum, methodStr, true);
            }
            catch
            {
                return new ErrorResponse($"Unknown extrude method '{methodStr}'. Valid: FaceNormal, VertexNormal, IndividualFaces");
            }

            var extrudeMethodInfo = _extrudeElementsType?.GetMethod(
                "Extrude",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { _proBuilderMeshType, faces.GetType(), _extrudeMethodEnum, typeof(float) },
                null
            );

            if (extrudeMethodInfo == null)
                return new ErrorResponse("ExtrudeElements.Extrude method not found.");

            Undo.RegisterCompleteObjectUndo(pbMesh, "Extrude Faces");
            if (extrudeMethodInfo.Invoke(null, new object[] { pbMesh, faces, extrudeMethod, distance }) is false)
                return new ErrorResponse("ProBuilder could not extrude the selected faces.");
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Extruded {faces.Length} face(s) by {distance}",
                new
                {
                    facesExtruded = faces.Length,
                    distance,
                    method = methodStr,
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        private static object ExtrudeEdges(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "edgeIndices", "edge_indices", "edges", "distance", "asGroup", "as_group");

            int edgeCount;
            Array edgeArray;
            try
            {
                edgeArray = ResolveEdges(pbMesh, props, out edgeCount);
            }
            catch (Exception ex)
            {
                return new ErrorResponse(ex.Message);
            }

            float distance = props["distance"]?.ReadScalar<float?>() ?? 0.5f;
            bool asGroup = props["asGroup"]?.ReadScalar<bool?>() ?? props["as_group"]?.ReadScalar<bool?>() ?? true;

            if (LegacyMesh)
                InvokeLegacyEdit(
                    _extrudeElementsType,
                    "Extrude",
                    new[] { _proBuilderMeshType, edgeArray.GetType(), typeof(float), typeof(bool), typeof(bool), edgeArray.GetType().MakeByRefType() },
                    new object[] { pbMesh, edgeArray, distance, asGroup, true, null },
                    5,
                    pbMesh,
                    "Extrude Edges"
                );
            else
            {
                var extrudeMethod = _extrudeElementsType?.GetMethod(
                    "Extrude",
                    new[] { _proBuilderMeshType, edgeArray.GetType(), typeof(float), typeof(bool), typeof(bool) }
                );
                if (extrudeMethod == null)
                    return new ErrorResponse("ExtrudeElements.Extrude (edges) method not found.");
                Undo.RegisterCompleteObjectUndo(pbMesh, "Extrude Edges");
                extrudeMethod.Invoke(null, new object[] { pbMesh, edgeArray, distance, asGroup, true });
            }
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Extruded {edgeCount} edge(s) by {distance}",
                new
                {
                    edgesExtruded = edgeCount,
                    distance,
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        private static object BevelEdges(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "edgeIndices", "edge_indices", "edges", "amount");

            int edgeCount;
            Array edgeArray;
            try
            {
                edgeArray = ResolveEdges(pbMesh, props, out edgeCount);
            }
            catch (Exception ex)
            {
                return new ErrorResponse(ex.Message);
            }

            float amount = props["amount"]?.ReadScalar<float?>() ?? 0.1f;

            if (_bevelType == null)
                return new ErrorResponse("Bevel type not found in ProBuilder assembly.");

            var typedList = ToTypedEdgeList(edgeArray);
            var edgeList = typeof(IList<>).MakeGenericType(_edgeType);
            if (LegacyMesh)
                InvokeLegacyEdit(
                    _bevelType,
                    "BevelEdges",
                    new[] { _proBuilderMeshType, edgeList, typeof(float), typeof(List<>).MakeGenericType(_faceType).MakeByRefType() },
                    new object[] { pbMesh, typedList, amount, null },
                    3,
                    pbMesh,
                    "Bevel Edges"
                );
            else
            {
                var bevelMethod = _bevelType.GetMethod("BevelEdges", new[] { _proBuilderMeshType, edgeList, typeof(float) });
                if (bevelMethod == null)
                    return new ErrorResponse("Bevel.BevelEdges method not found.");
                Undo.RegisterCompleteObjectUndo(pbMesh, "Bevel Edges");
                bevelMethod.Invoke(null, new object[] { pbMesh, typedList, amount });
            }
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Beveled {edgeCount} edge(s) with amount {amount}",
                new
                {
                    edgesBeveled = edgeCount,
                    amount,
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        private static object Subdivide(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices");

            if (_connectElementsType == null)
                return new ErrorResponse("ConnectElements type not found.");

            var faceIndicesToken = props["faceIndices"] ?? props["face_indices"];

            // Get faces to subdivide (all faces if none specified)
            var faces = GetFacesByIndices(pbMesh, faceIndicesToken);
            var faceList = ToTypedFaceList(faces);

            ConnectNative(pbMesh, faceList, _faceType, "Subdivide");

            return new SuccessResponse("Subdivided mesh", new { faceCount = GetFaceCount(pbMesh), vertexCount = GetVertexCount(pbMesh) });
        }

        private static object DeleteFaces(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices");
            var faceIndicesToken = props["faceIndices"] ?? props["face_indices"];
            if (faceIndicesToken == null)
                return new ErrorResponse("faceIndices parameter is required.");

            if (_deleteElementsType == null)
                return new ErrorResponse("DeleteElements type not found.");

            var faceIndices = PropertyConversion.ConvertTo<int[]>(faceIndicesToken);
            if (faceIndices == null)
                return new ErrorResponse("faceIndices must be an array, not null.");

            int faceCount = GetFaceCount(pbMesh);
            foreach (int index in faceIndices)
                if (index < 0 || index >= faceCount)
                    return new ErrorResponse($"Face index {index} out of range (0-{faceCount - 1}).");

            // Prefer DeleteFaces(ProBuilderMesh, IList<int>) overload
            var deleteMethod = _deleteElementsType.GetMethod(
                "DeleteFaces",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { _proBuilderMeshType, typeof(IList<int>) },
                null
            );

            if (deleteMethod != null)
            {
                Undo.RegisterCompleteObjectUndo(pbMesh, "Delete Faces");
                deleteMethod.Invoke(null, new object[] { pbMesh, faceIndices.ToList() });
            }
            else
            {
                // Try int[] overload
                deleteMethod = _deleteElementsType.GetMethod(
                    "DeleteFaces",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { _proBuilderMeshType, typeof(int[]) },
                    null
                );

                if (deleteMethod == null)
                {
                    // Try IEnumerable<Face> overload
                    var faces = GetFacesByIndices(pbMesh, faceIndicesToken);
                    deleteMethod = _deleteElementsType.GetMethod(
                        "DeleteFaces",
                        BindingFlags.Static | BindingFlags.Public,
                        null,
                        new[] { _proBuilderMeshType, faces.GetType() },
                        null
                    );

                    if (deleteMethod == null)
                        return new ErrorResponse("DeleteElements.DeleteFaces method not found.");

                    Undo.RegisterCompleteObjectUndo(pbMesh, "Delete Faces");
                    deleteMethod.Invoke(null, new object[] { pbMesh, faces });
                }
                else
                {
                    Undo.RegisterCompleteObjectUndo(pbMesh, "Delete Faces");
                    deleteMethod.Invoke(null, new object[] { pbMesh, faceIndices });
                }
            }

            RefreshMesh(pbMesh);

            return new SuccessResponse($"Deleted {faceIndices.Length} face(s)", new { facesDeleted = faceIndices.Length, faceCount = GetFaceCount(pbMesh) });
        }

        private static object BridgeEdges(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(
                @params,
                "edgeA",
                "edge_a",
                "edgeB",
                "edge_b",
                "allowNonManifold",
                "allow_non_manifold",
                "allowNonManifoldGeometry",
                "allow_non_manifold_geometry"
            );

            if (_appendElementsType == null)
                return new ErrorResponse("AppendElements type not found.");

            var edgeAToken = props["edgeA"] ?? props["edge_a"];
            var edgeBToken = props["edgeB"] ?? props["edge_b"];
            if (edgeAToken == null || edgeBToken == null)
                return new ErrorResponse("edgeA and edgeB parameters are required (as {a, b} vertex index pairs).");

            var edgeA = ParseBoundedEdge(pbMesh, edgeAToken);
            var edgeB = ParseBoundedEdge(pbMesh, edgeBToken);

            bool allowNonManifold = props["allowNonManifold"]?.ReadScalar<bool?>()
                ?? props["allow_non_manifold"]?.ReadScalar<bool?>()
                ?? props["allowNonManifoldGeometry"]?.ReadScalar<bool?>()
                ?? props["allow_non_manifold_geometry"]?.ReadScalar<bool?>()
                ?? false;

            // Try overload with allowNonManifoldGeometry parameter first
            var bridgeType = LegacyMesh ? LegacyOperation("MeshOps") : _appendElementsType;
            var bridgeMethod = bridgeType?.GetMethod(
                "Bridge",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { _proBuilderMeshType, _edgeType, _edgeType, typeof(bool) },
                null
            );

            object result;
            if (bridgeMethod != null)
            {
                Undo.RegisterCompleteObjectUndo(pbMesh, "Bridge Edges");
                // pb_MeshOps names the flag enforcePerimiterEdgesOnly; AppendElements names it allowNonManifoldGeometry.
                result = bridgeMethod.Invoke(null, new object[] { pbMesh, edgeA, edgeB, LegacyMesh ? !allowNonManifold : allowNonManifold });
            }
            else
            {
                // Fallback without allowNonManifold
                bridgeMethod = bridgeType?.GetMethod(
                    "Bridge",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { _proBuilderMeshType, _edgeType, _edgeType },
                    null
                );

                if (bridgeMethod == null || allowNonManifold)
                    return new ErrorResponse("AppendElements.Bridge method not found.");

                Undo.RegisterCompleteObjectUndo(pbMesh, "Bridge Edges");
                result = bridgeMethod.Invoke(null, new object[] { pbMesh, edgeA, edgeB });
            }

            RefreshMesh(pbMesh);

            bool created = result is bool success ? success : result != null;
            return new SuccessResponse(created ? "Bridged edges" : "No bridge was created", new { bridgeCreated = created, faceCount = GetFaceCount(pbMesh) });
        }

        private static object ConnectElements(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices", "edgeIndices", "edge_indices", "edges");

            if (_connectElementsType == null)
                return new ErrorResponse("ConnectElements type not found.");

            var faceIndicesToken = props["faceIndices"] ?? props["face_indices"];
            var edgeIndicesToken = props["edgeIndices"] ?? props["edge_indices"];
            var edgePairsToken = props["edges"];

            if (faceIndicesToken != null)
                ConnectNative(pbMesh, ToTypedFaceList(GetFacesByIndices(pbMesh, faceIndicesToken)), _faceType, "Connect Elements");
            else if (edgeIndicesToken != null || edgePairsToken != null)
                ConnectNative(pbMesh, ToTypedEdgeList(ResolveEdges(pbMesh, props, out _)), _edgeType, "Connect Elements");
            else
                return new ErrorResponse("Either faceIndices or edgeIndices/edges parameter is required.");

            return new SuccessResponse("Connected elements", new { faceCount = GetFaceCount(pbMesh) });
        }

        private static void ConnectNative(Component mesh, object selection, Type element, string undoName)
        {
            Type sequence = typeof(IEnumerable<>).MakeGenericType(element);
            Type[] signature = LegacyMesh
                ? new[] { _proBuilderMeshType, sequence, _faceType.MakeArrayType().MakeByRefType() }
                : new[] { _proBuilderMeshType, sequence };
            var method = _connectElementsType.GetMethod("Connect", signature);
            if (method == null)
                throw new MissingMethodException("ConnectElements.Connect method not found.");
            var status = LegacyMesh ? method.ReturnType.GetField("status") : null;
            var tupleFaces = method.ReturnType.GetProperty("item1");
            bool returnsFaces = method.ReturnType == _faceType.MakeArrayType();
            if (LegacyMesh ? (status == null || !method.GetParameters()[2].IsOut) : (!returnsFaces && tupleFaces == null && method.ReturnType != typeof(void)))
                throw new MissingMethodException("Unsupported ConnectElements.Connect result.");
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                Undo.RegisterCompleteObjectUndo(mesh, undoName);
                var output = mesh.TryGetComponent(out MeshFilter meshFilter) ? meshFilter.sharedMesh : null;
                if (output != null && !AssetDatabase.Contains(output))
                    Undo.RegisterCompleteObjectUndo(output, undoName);
                object[] arguments = LegacyMesh ? new[] { mesh, selection, null } : new[] { mesh, selection };
                object result = method.Invoke(null, arguments);
                Array faces =
                    LegacyMesh ? arguments[2] as Array
                    : returnsFaces ? result as Array
                    : tupleFaces?.GetValue(result) as Array;
                if (
                    (LegacyMesh && status.GetValue(result)?.ToString() != "Success")
                    || (method.ReturnType != typeof(void) && (faces == null || faces.Length == 0))
                )
                    throw new InvalidOperationException("ProBuilder could not connect the selected elements.");
                RefreshMesh(mesh);
            }
            catch
            {
                Undo.RevertAllDownToGroup(group);
                throw;
            }
        }

        private static object DetachFaces(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices", "deleteSourceFaces", "delete_source_faces", "deleteSource", "delete_source");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            if (_extrudeElementsType == null)
                return new ErrorResponse("ExtrudeElements type not found.");

            bool deleteSource = props["deleteSourceFaces"]?.ReadScalar<bool?>()
                ?? props["delete_source_faces"]?.ReadScalar<bool?>()
                ?? props["deleteSource"]?.ReadScalar<bool?>()
                ?? props["delete_source"]?.ReadScalar<bool?>()
                ?? false;

            var faceList = ToTypedFaceList(faces);

            // Try overload: DetachFaces(ProBuilderMesh, IEnumerable<Face>, bool)
            var detachType = LegacyMesh ? LegacyOperation("MeshOps") : _extrudeElementsType;
            var detachMethod = detachType
                .GetMethods(BindingFlags.Static | BindingFlags.Public)
                .FirstOrDefault(m =>
                    m.Name == "DetachFaces"
                    && m.GetParameters().Length == 3
                    && m.GetParameters()[1].ParameterType.IsAssignableFrom(faceList.GetType())
                    && m.GetParameters()[2].ParameterType == typeof(bool)
                );

            if (detachMethod != null)
            {
                Undo.RegisterCompleteObjectUndo(pbMesh, "Detach Faces");
                detachMethod.Invoke(null, new object[] { pbMesh, faceList, deleteSource });
            }
            else
            {
                // Fallback: DetachFaces(ProBuilderMesh, IEnumerable<Face>)
                if (!deleteSource)
                    return new ErrorResponse("This ProBuilder DetachFaces API always removes the source faces. Set deleteSourceFaces to true to use it.");
                detachMethod = detachType
                    .GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .FirstOrDefault(m =>
                        m.Name == "DetachFaces" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType.IsAssignableFrom(faceList.GetType())
                    );

                if (detachMethod == null)
                    return new ErrorResponse("ExtrudeElements.DetachFaces method not found.");

                Undo.RegisterCompleteObjectUndo(pbMesh, "Detach Faces");
                detachMethod.Invoke(null, new object[] { pbMesh, faceList });
            }

            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Detached {faces.Length} face(s)",
                new
                {
                    facesDetached = faces.Length,
                    deleteSourceFaces = deleteSource,
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        private static object FlipNormals(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            Undo.RegisterCompleteObjectUndo(pbMesh, "Flip Normals");

            var reverseMethod = _faceType.GetMethod(LegacyMesh ? "ReverseIndices" : "Reverse", Type.EmptyTypes);
            if (reverseMethod == null)
                return new ErrorResponse("Face.Reverse method not found.");

            foreach (var face in faces)
                reverseMethod.Invoke(face, null);

            RefreshMesh(pbMesh);

            return new SuccessResponse($"Flipped normals on {faces.Length} face(s)", new { facesFlipped = faces.Length });
        }

        private static object MergeFaces(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            if (_mergeElementsType == null)
                return new ErrorResponse("MergeElements type not found.");

            Undo.RegisterCompleteObjectUndo(pbMesh, "Merge Faces");

            var faceList = ToTypedFaceList(faces);

            var mergeMethod = _mergeElementsType
                .GetMethods(BindingFlags.Static | BindingFlags.Public)
                .FirstOrDefault(m =>
                    m.Name == "Merge" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType.IsAssignableFrom(faceList.GetType())
                );

            if (mergeMethod == null)
                return new ErrorResponse("MergeElements.Merge method not found.");

            mergeMethod.Invoke(null, new object[] { pbMesh, faceList });
            RefreshMesh(pbMesh);

            return new SuccessResponse($"Merged {faces.Length} face(s)", new { facesMerged = faces.Length, faceCount = GetFaceCount(pbMesh) });
        }

        internal static bool FitsOneMesh(IEnumerable<int> counts)
        {
            int available = 65534;
            foreach (int count in counts)
            {
                if (count < 0 || count > available)
                    return false;
                available -= count;
            }
            return true;
        }

        private static void RequireOneOutput(List<Component> inputs)
        {
            if (!FitsOneMesh(inputs.Select(GetVertexCount)))
                throw new InvalidOperationException("A single ProBuilder merge requires at most 65,534 vertices after conversion. Merge smaller groups.");
        }

        private static object CombineMeshes(JObject @params)
        {
            var props = ExtractProperties(@params, "targets");
            var targetsToken = props["targets"];
            if (targetsToken == null)
                return new ErrorResponse("targets parameter is required (list of GameObject names/paths/ids).");

            if (_combineMeshesType == null)
                return new ErrorResponse("CombineMeshes type not found.");

            var targets = targetsToken.ToObject<string[]>();
            var pbMeshes = new List<Component>();
            var seen = new HashSet<int>();

            foreach (var targetStr in targets)
            {
                var go = ResolveListedTarget(targetStr, seen);
                if (go == null)
                    return new ErrorResponse($"GameObject not found: {targetStr}");
                var pbMesh = GetProBuilderMesh(go);
                if (pbMesh == null)
                    return new ErrorResponse($"GameObject '{go.name}' does not have a ProBuilderMesh component.");
                pbMeshes.Add(pbMesh);
            }

            if (pbMeshes.Count < 2)
                return new ErrorResponse("At least 2 ProBuilder meshes are required for combining.");

            var listType = typeof(List<>).MakeGenericType(_proBuilderMeshType);
            var typedList = Activator.CreateInstance(listType) as System.Collections.IList;
            foreach (var m in pbMeshes)
                typedList.Add(m);

            var combineMethod = _combineMeshesType.GetMethod("Combine", new[] { listType, _proBuilderMeshType });

            if (combineMethod == null)
                return new ErrorResponse("CombineMeshes.Combine method not found.");

            RequireOneOutput(pbMeshes);
            Undo.RegisterCompleteObjectUndo(pbMeshes[0], "Combine Meshes");
            combineMethod.Invoke(null, new object[] { typedList, pbMeshes[0] });
            RefreshMesh(pbMeshes[0]);

            return new SuccessResponse(
                $"Combined {pbMeshes.Count} meshes into the first target. Other source objects remain in the scene and can overlap the result.",
                new
                {
                    meshesCombined = pbMeshes.Count,
                    sourcesRetained = true,
                    targetName = pbMeshes[0].gameObject.name,
                    faceCount = GetFaceCount(pbMeshes[0]),
                }
            );
        }

        private static Component ConvertToProBuilderInternal(GameObject go)
        {
            var existingPB = GetProBuilderMesh(go);
            if (existingPB != null)
                return existingPB;

            var meshFilter = go.GetComponent<MeshFilter>();
            if (meshFilter == null || meshFilter.sharedMesh == null)
                return null;

            if (_meshImporterType == null)
                return null;

            return ImportProBuilderMesh(go, meshFilter);
        }

        private static void ResolveMeshImporter(out ConstructorInfo importerCtor, out MethodInfo importMethod)
        {
            if (_meshImporterType == null)
                throw new InvalidOperationException("MeshImporter type not found.");
            importerCtor = _meshImporterType.GetConstructor(new[] { typeof(Mesh), typeof(Material[]), _proBuilderMeshType })
                ?? _meshImporterType.GetConstructor(new[] { _proBuilderMeshType });
            if (importerCtor == null)
                throw new InvalidOperationException("MeshImporter constructor not found.");

            if (LegacyMesh)
            {
                var settings = _meshImporterType.GetNestedType("Settings");
                importMethod = settings == null ? null : _meshImporterType.GetMethod("Import", new[] { typeof(Mesh), typeof(Material[]), settings });
                if (importMethod?.ReturnType != typeof(bool) || settings.GetProperty("Default") == null)
                    throw new InvalidOperationException("Supported legacy MeshImporter.Import method not found.");
                return;
            }

            var importSettings = _meshImporterType.Assembly.GetType("UnityEngine.ProBuilder.MeshOperations.MeshImportSettings");
            if (importSettings != null && importerCtor.GetParameters().Length == 1)
            {
                importMethod = _meshImporterType.GetMethod("Import", new[] { typeof(Mesh), typeof(Material[]), importSettings });
                if (importMethod?.ReturnType == typeof(void) && importMethod.GetParameters()[2].HasDefaultValue)
                    return;
            }
            importMethod = _meshImporterType
                .GetMethods(BindingFlags.Instance | BindingFlags.Public)
                .Where(m => m.Name == "Import")
                .OrderBy(m => m.GetParameters().Length)
                .FirstOrDefault();
            if (importMethod == null || importMethod.GetParameters().Length > 1)
                throw new InvalidOperationException("Supported MeshImporter.Import method not found.");
        }

        private static Component ImportProBuilderMesh(GameObject go, MeshFilter meshFilter)
        {
            ResolveMeshImporter(out ConstructorInfo importerCtor, out MethodInfo importMethod);
            ValidateImportSource(meshFilter.sharedMesh);

            var renderer = go.GetComponent<MeshRenderer>();
            var materials = renderer != null ? renderer.sharedMaterials : new Material[0];
            // Adding ProBuilderMesh can clear the MeshFilter binding from Awake.
            var sourceMesh = meshFilter.sharedMesh;
            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            Undo.RegisterCompleteObjectUndo(meshFilter, "Convert to ProBuilder");
            if (renderer != null)
                Undo.RegisterCompleteObjectUndo(renderer, "Convert to ProBuilder");
#if MCP_FOR_UNITY_PHYSICS
            if (go.TryGetComponent(out MeshCollider collider))
                Undo.RegisterCompleteObjectUndo(collider, "Convert to ProBuilder");
#endif

            Component pbMesh = null;
            bool completed = false;
            try
            {
                meshFilter.sharedMesh = null; // Protect the borrowed input from package Awake/OnDestroy.
                pbMesh = Undo.AddComponent(go, _proBuilderMeshType);
                if (LegacyMesh && meshFilter.sharedMesh == null)
                {
                    // The 3.x importer reads destination normals, tangents and UV2 before the first ToMesh.
                    var output = new Mesh();
                    Undo.RegisterCreatedObjectUndo(output, "Convert to ProBuilder");
                    meshFilter.sharedMesh = output;
                }
                var importer =
                    importerCtor.GetParameters().Length == 3
                        ? importerCtor.Invoke(new object[] { sourceMesh, materials, pbMesh })
                        : importerCtor.Invoke(new object[] { pbMesh });
                var parameters = importMethod.GetParameters();
                object[] arguments = null;
                if (parameters.Length == 1)
                {
                    var parameter = parameters[0];
                    arguments = new[]
                    {
                        parameter.ParameterType == typeof(Mesh) ? (object)sourceMesh
                        : parameter.HasDefaultValue ? parameter.DefaultValue
                        : null,
                    };
                }
                if (LegacyMesh)
                    arguments = new object[] { sourceMesh, materials, parameters[2].ParameterType.GetProperty("Default").GetValue(null) };
                else if (parameters.Length == 3)
                    arguments = new object[] { sourceMesh, materials, parameters[2].DefaultValue };
                if (importMethod.Invoke(importer, arguments) is false && !LegacyMesh)
                    throw new InvalidOperationException("ProBuilder could not import the source mesh.");
                RefreshMesh(pbMesh);
                // The published 3.x importer returns false even after its successful path.
                // Verify the rebuilt output against the accepted triangle/quad source before retaining the component.
                if (LegacyMesh && (meshFilter.sharedMesh == null || TriangleCount(meshFilter.sharedMesh) != TriangleCount(sourceMesh)))
                    throw new InvalidOperationException("ProBuilder imported an incomplete source mesh.");
                completed = true;
                return pbMesh;
            }
            finally
            {
                if (!completed)
                {
                    try
                    {
                        // ProBuilder's OnDestroy deletes the bound mesh. Detach borrowed
                        // input/assets while allowing it to clean up its generated output.
                        var boundMesh = meshFilter.sharedMesh;
                        if (boundMesh == sourceMesh || (boundMesh != null && AssetDatabase.Contains(boundMesh)))
                            meshFilter.sharedMesh = null;
                        Undo.RevertAllDownToGroup(group);
                    }
                    finally
                    {
                        meshFilter.sharedMesh = sourceMesh;
                    }
                }
            }
        }

        private static long TriangleCount(Mesh mesh)
        {
            long count = 0;
            for (int i = 0; i < mesh.subMeshCount; i++)
                count += mesh.GetTopology(i) == MeshTopology.Quads ? mesh.GetIndexCount(i) / 4L * 2L : mesh.GetIndexCount(i) / 3L;
            return count;
        }

        private static void ValidateImportSource(Mesh source)
        {
            if (source == null)
                throw new ArgumentException("Source mesh is required for ProBuilder import.");
            if (!source.isReadable)
                throw new ArgumentException($"Mesh '{source.name}' must be readable for ProBuilder import.");
            for (int i = 0; i < source.subMeshCount; i++)
            {
                MeshTopology topology = source.GetTopology(i);
                if (topology != MeshTopology.Triangles && topology != MeshTopology.Quads)
                    throw new ArgumentException(
                        $"Mesh '{source.name}' submesh {i} uses unsupported topology {topology}; ProBuilder import requires Triangles or Quads."
                    );
            }
        }

        private static object MergeObjects(JObject @params)
        {
            var props = ExtractProperties(@params, "targets", "name");
            var targetsToken = props["targets"];
            if (targetsToken == null)
                return new ErrorResponse("targets parameter is required (list of GameObject names/paths/ids).");

            if (_combineMeshesType == null)
                return new ErrorResponse("CombineMeshes type not found. Ensure ProBuilder is installed.");

            var targets = targetsToken.ToObject<string[]>();
            if (targets.Length < 2)
                return new ErrorResponse("At least 2 targets are required for merging.");

            var pbMeshes = new List<Component>();
            var nonPbObjects = new List<GameObject>();
            var seen = new HashSet<int>();

            foreach (var targetStr in targets)
            {
                var go = ResolveListedTarget(targetStr, seen);
                if (go == null)
                    return new ErrorResponse($"GameObject not found: {targetStr}");
                var pbMesh = GetProBuilderMesh(go);
                if (pbMesh != null)
                    pbMeshes.Add(pbMesh);
                else
                    nonPbObjects.Add(go);
            }

            // Resolve every deterministic conversion requirement before importing the first source.
            foreach (var go in nonPbObjects)
            {
                var filter = go.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null)
                    return new ErrorResponse($"Failed to convert '{go.name}' to ProBuilder mesh.");
                ValidateImportSource(filter.sharedMesh);
            }
            if (nonPbObjects.Count > 0)
                ResolveMeshImporter(out _, out _);
            var listType = typeof(List<>).MakeGenericType(_proBuilderMeshType);
            var combineMethod = _combineMeshesType
                .GetMethods(BindingFlags.Static | BindingFlags.Public)
                .FirstOrDefault(m =>
                    m.Name == "Combine"
                    && m.GetParameters().Length == 2
                    && m.GetParameters()[0].ParameterType.IsAssignableFrom(listType)
                    && m.GetParameters()[1].ParameterType == _proBuilderMeshType
                );
            if (combineMethod == null)
                return new ErrorResponse("CombineMeshes.Combine method not found.");

            Undo.IncrementCurrentGroup();
            int group = Undo.GetCurrentGroup();
            try
            {
                foreach (var go in nonPbObjects)
                {
                    var converted = ConvertToProBuilderInternal(go);
                    if (converted == null)
                        throw new InvalidOperationException($"Failed to convert '{go.name}' to ProBuilder mesh.");
                    pbMeshes.Add(converted);
                }

                if (pbMeshes.Count < 2)
                    throw new InvalidOperationException("Need at least 2 meshes after conversion.");

                RequireOneOutput(pbMeshes);
                Undo.RegisterCompleteObjectUndo(pbMeshes[0], "Merge Objects");

                var typedList = Activator.CreateInstance(listType) as System.Collections.IList;
                foreach (var m in pbMeshes)
                    typedList.Add(m);

                combineMethod.Invoke(null, new object[] { typedList, pbMeshes[0] });
                RefreshMesh(pbMeshes[0]);

                string resultName = props["name"]?.ToString();
                if (!string.IsNullOrEmpty(resultName))
                {
                    Undo.RecordObject(pbMeshes[0].gameObject, "Rename Merged Object");
                    pbMeshes[0].gameObject.name = resultName;
                }

                Undo.CollapseUndoOperations(group);
                return new SuccessResponse(
                    $"Merged {targets.Length} objects into '{pbMeshes[0].gameObject.name}'. Other source objects remain in the scene and can overlap the result.",
                    new
                    {
                        mergedCount = targets.Length,
                        sourcesRetained = true,
                        convertedCount = nonPbObjects.Count,
                        targetName = pbMeshes[0].gameObject.name,
                        faceCount = GetFaceCount(pbMeshes[0]),
                        vertexCount = GetVertexCount(pbMeshes[0]),
                    }
                );
            }
            catch
            {
                Undo.RevertAllDownToGroup(group);
                throw;
            }
        }

        private static object DuplicateAndFlip(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            if (_appendElementsType == null)
                return new ErrorResponse("AppendElements type not found.");

            Undo.RegisterCompleteObjectUndo(pbMesh, "Duplicate and Flip");

            // DuplicateAndFlip(ProBuilderMesh, Face[])
            var faceArrayType = Array.CreateInstance(_faceType, 0).GetType();
            var dupMethod = (LegacyMesh ? _deleteElementsType : _appendElementsType)?.GetMethod(
                "DuplicateAndFlip",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { _proBuilderMeshType, faceArrayType },
                null
            );

            if (dupMethod == null)
                return new ErrorResponse("AppendElements.DuplicateAndFlip method not found.");

            dupMethod.Invoke(null, new object[] { pbMesh, faces });
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Duplicated and flipped {faces.Length} face(s)",
                new { facesDuplicated = faces.Length, faceCount = GetFaceCount(pbMesh) }
            );
        }

        private static object CreatePolygon(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "vertexIndices", "vertex_indices", "unordered");

            var vertexIndicesToken = props["vertexIndices"] ?? props["vertex_indices"];
            if (vertexIndicesToken == null)
                return new ErrorResponse("vertexIndices parameter is required.");

            if (_appendElementsType == null)
                return new ErrorResponse("AppendElements type not found.");

            var vertexIndices = PropertyConversion.ConvertTo<int[]>(vertexIndicesToken);
            string indicesError = ValidateVertexIndices(pbMesh, vertexIndices);
            if (indicesError != null)
                return new ErrorResponse(indicesError);
            bool unordered = props["unordered"]?.ReadScalar<bool?>() ?? true;

            object result;
            if (LegacyMesh)
                result = InvokeLegacyEdit(
                    _appendElementsType,
                    "CreatePolygon",
                    new[] { _proBuilderMeshType, typeof(IList<int>), typeof(bool), _faceType.MakeByRefType() },
                    new object[] { pbMesh, vertexIndices, unordered, null },
                    3,
                    pbMesh,
                    "Create Polygon"
                );
            else
            {
                var method = _appendElementsType.GetMethod("CreatePolygon", new[] { _proBuilderMeshType, typeof(IList<int>), typeof(bool) });
                if (method == null)
                    return new ErrorResponse("AppendElements.CreatePolygon method not found.");
                Undo.RegisterCompleteObjectUndo(pbMesh, "Create Polygon");
                result = method.Invoke(null, new object[] { pbMesh, vertexIndices, unordered });
            }
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Created polygon from {vertexIndices.Length} vertices",
                new
                {
                    vertexCount = vertexIndices.Length,
                    unordered,
                    faceCreated = result != null,
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        // =====================================================================
        // Vertex Operations
        // =====================================================================

        private static object MergeVertices(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "vertexIndices", "vertex_indices", "collapseToFirst", "collapse_to_first");
            var vertexIndicesToken = props["vertexIndices"] ?? props["vertex_indices"];
            if (vertexIndicesToken == null)
                return new ErrorResponse("vertexIndices parameter is required.");

            var vertexIndices = PropertyConversion.ConvertTo<int[]>(vertexIndicesToken);
            string indicesError = ValidateVertexIndices(pbMesh, vertexIndices, requireNonempty: true);
            if (indicesError != null)
                return new ErrorResponse(indicesError);
            bool collapseToFirst = props["collapseToFirst"]?.ReadScalar<bool?>() ?? props["collapse_to_first"]?.ReadScalar<bool?>() ?? false;

            if (_vertexEditingType == null)
                return new ErrorResponse("VertexEditing type not found.");

            object result;
            if (LegacyMesh)
                result = InvokeLegacyEdit(
                    _vertexEditingType,
                    "MergeVertices",
                    new[] { _proBuilderMeshType, typeof(int[]), typeof(int).MakeByRefType(), typeof(bool) },
                    new object[] { pbMesh, vertexIndices, null, collapseToFirst },
                    2,
                    pbMesh,
                    "Merge Vertices"
                );
            else
            {
                var method = _vertexEditingType.GetMethod("MergeVertices", new[] { _proBuilderMeshType, typeof(int[]), typeof(bool) });
                if (method == null)
                    return new ErrorResponse("VertexEditing.MergeVertices method not found.");
                Undo.RegisterCompleteObjectUndo(pbMesh, "Merge Vertices");
                result = method.Invoke(null, new object[] { pbMesh, vertexIndices, collapseToFirst });
            }
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Merged {vertexIndices.Length} vertices",
                new
                {
                    verticesMerged = vertexIndices.Length,
                    collapseToFirst,
                    resultIndex = result is int idx ? idx : -1,
                    vertexCount = GetVertexCount(pbMesh),
                }
            );
        }

        private static object WeldVertices(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "vertexIndices", "vertex_indices", "radius", "neighborRadius", "neighbor_radius");
            var vertexIndicesToken = props["vertexIndices"] ?? props["vertex_indices"];
            if (vertexIndicesToken == null)
                return new ErrorResponse("vertexIndices parameter is required.");

            var vertexIndices = PropertyConversion.ConvertTo<int[]>(vertexIndicesToken);
            string indicesError = ValidateVertexIndices(pbMesh, vertexIndices);
            if (indicesError != null)
                return new ErrorResponse(indicesError);
            float neighborRadius = props["radius"]?.ReadScalar<float?>()
                ?? props["neighborRadius"]?.ReadScalar<float?>()
                ?? props["neighbor_radius"]?.ReadScalar<float?>()
                ?? 0.01f;

            if (_vertexEditingType == null)
                return new ErrorResponse("VertexEditing type not found.");

            object result;
            if (LegacyMesh)
                result = InvokeLegacyEdit(
                    LegacyOperation("WeldVertices"),
                    "WeldVertices",
                    new[] { _proBuilderMeshType, typeof(int[]), typeof(float), typeof(int[]).MakeByRefType() },
                    new object[] { pbMesh, vertexIndices, neighborRadius, null },
                    3,
                    pbMesh,
                    "Weld Vertices"
                );
            else
            {
                var method = _vertexEditingType.GetMethod("WeldVertices", new[] { _proBuilderMeshType, typeof(IEnumerable<int>), typeof(float) });
                if (method == null)
                    return new ErrorResponse("VertexEditing.WeldVertices method not found.");
                Undo.RegisterCompleteObjectUndo(pbMesh, "Weld Vertices");
                result = method.Invoke(null, new object[] { pbMesh, vertexIndices, neighborRadius });
            }
            RefreshMesh(pbMesh);

            int[] newIndices = result as int[] ?? Array.Empty<int>();

            return new SuccessResponse(
                $"Welded vertices within radius {neighborRadius}",
                new
                {
                    inputCount = vertexIndices.Length,
                    resultCount = newIndices.Length,
                    radius = neighborRadius,
                    vertexCount = GetVertexCount(pbMesh),
                }
            );
        }

        private static object SplitVertices(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "vertexIndices", "vertex_indices");
            var vertexIndicesToken = props["vertexIndices"] ?? props["vertex_indices"];
            if (vertexIndicesToken == null)
                return new ErrorResponse("vertexIndices parameter is required.");

            var vertexIndices = PropertyConversion.ConvertTo<int[]>(vertexIndicesToken);
            string indicesError = ValidateVertexIndices(pbMesh, vertexIndices);
            if (indicesError != null)
                return new ErrorResponse(indicesError);

            if (_vertexEditingType == null)
                return new ErrorResponse("VertexEditing type not found.");

            // SplitVertices(ProBuilderMesh mesh, IEnumerable<int> vertices)
            var splitMethod = _vertexEditingType.GetMethod(
                "SplitVertices",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { _proBuilderMeshType, typeof(IEnumerable<int>) },
                null
            );

            // Other overloads can take an Edge, which cannot represent a vertex selection.

            if (splitMethod == null)
                return new ErrorResponse("VertexEditing.SplitVertices method not found.");

            Undo.RegisterCompleteObjectUndo(pbMesh, "Split Vertices");
            splitMethod.Invoke(null, new object[] { pbMesh, vertexIndices.ToList() });
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Split {vertexIndices.Length} vertices",
                new { verticesSplit = vertexIndices.Length, vertexCount = GetVertexCount(pbMesh) }
            );
        }

        private static object MoveVertices(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "vertexIndices", "vertex_indices", "offset");
            var vertexIndicesToken = props["vertexIndices"] ?? props["vertex_indices"];
            if (vertexIndicesToken == null)
                return new ErrorResponse("vertexIndices parameter is required.");

            var offsetToken = props["offset"];
            if (offsetToken == null)
                return new ErrorResponse("offset parameter is required ([x,y,z]).");

            var vertexIndices = PropertyConversion.ConvertTo<int[]>(vertexIndicesToken);
            var parsedOffset = VectorParsing.ParseVector3(offsetToken);
            if (!parsedOffset.HasValue)
                return new ErrorResponse("offset must be a valid vector ([x,y,z] or {x,y,z}).");
            var offset = parsedOffset.Value;

            // Get positions via property and modify directly
            var positionsProperty = PositionsProperty;
            if (positionsProperty == null)
                return new ErrorResponse("Could not access positions property.");

            var positions = positionsProperty.GetValue(pbMesh) as IList<Vector3>;
            if (positions == null)
                return new ErrorResponse("Could not read positions.");

            var posList = new List<Vector3>(positions);
            foreach (int idx in vertexIndices)
            {
                if (idx < 0 || idx >= posList.Count)
                    return new ErrorResponse($"Vertex index {idx} out of range (0-{posList.Count - 1}).");
                posList[idx] += offset;
            }

            // Set positions back via property setter
            if (ProBuilderMeshUtils.CanSetPositions())
            {
                Undo.RegisterCompleteObjectUndo(pbMesh, "Move Vertices");
                ProBuilderMeshUtils.SetVertexPositions(pbMesh, posList.ToArray());
            }
            else
            {
                // Try SetPositions method
                var setPositionsMethod = _proBuilderMeshType.GetMethod("SetPositions", BindingFlags.Instance | BindingFlags.Public);
                if (setPositionsMethod != null)
                {
                    Undo.RegisterCompleteObjectUndo(pbMesh, "Move Vertices");
                    setPositionsMethod.Invoke(pbMesh, new object[] { posList.ToArray() });
                }
                else
                {
                    // Try RebuildWithPositionsAndFaces
                    var rebuildMethod = _proBuilderMeshType.GetMethod("RebuildWithPositionsAndFaces", BindingFlags.Instance | BindingFlags.Public);
                    if (rebuildMethod != null)
                    {
                        var allFaces = GetFacesArray(pbMesh);
                        Undo.RegisterCompleteObjectUndo(pbMesh, "Move Vertices");
                        rebuildMethod.Invoke(pbMesh, new object[] { posList, allFaces });
                    }
                    else
                    {
                        return new ErrorResponse("Cannot set vertex positions on ProBuilderMesh.");
                    }
                }
            }

            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Moved {vertexIndices.Length} vertices by ({offset.x}, {offset.y}, {offset.z})",
                new { verticesMoved = vertexIndices.Length, offset = new[] { offset.x, offset.y, offset.z } }
            );
        }

        private static object InsertVertex(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "point", "position", "edge", "faceIndex", "face_index");

            if (_appendElementsType == null)
                return new ErrorResponse("AppendElements type not found.");

            var pointToken = props["point"] ?? props["position"];
            if (pointToken == null || pointToken.Type == JTokenType.Null)
                return new ErrorResponse("point parameter is required ([x,y,z] in local space).");

            // Insert requires every coordinate; optional vector parsing otherwise defaults null scalars to zero.
            if (
                pointToken is JArray pointArray
                    && pointArray.Count >= 3
                    && (pointArray[0].Type == JTokenType.Null || pointArray[1].Type == JTokenType.Null || pointArray[2].Type == JTokenType.Null)
                || pointToken is JObject pointObject
                    && pointObject.ContainsKey("x")
                    && pointObject.ContainsKey("y")
                    && pointObject.ContainsKey("z")
                    && (pointObject["x"].Type == JTokenType.Null || pointObject["y"].Type == JTokenType.Null || pointObject["z"].Type == JTokenType.Null)
            )
                return new ErrorResponse("point must specify non-null x, y and z coordinates.");

            var point = ParseVector3(pointToken);

            var edgeToken = props["edge"];
            if (edgeToken != null)
            {
                // InsertVertexOnEdge(ProBuilderMesh mesh, Edge edge, Vector3 point)
                var edge = ParseBoundedEdge(pbMesh, edgeToken);

                var insertMethod = _appendElementsType.GetMethod(
                    "InsertVertexOnEdge",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { _proBuilderMeshType, _edgeType, typeof(Vector3) },
                    null
                );

                if (insertMethod == null)
                    return new ErrorResponse("AppendElements.InsertVertexOnEdge method not found.");

                Undo.RegisterCompleteObjectUndo(pbMesh, "Insert Vertex");
                insertMethod.Invoke(null, new object[] { pbMesh, edge, point });
            }
            else
            {
                var faceIndexToken = props["faceIndex"] ?? props["face_index"];
                if (faceIndexToken == null || faceIndexToken.Type == JTokenType.Null)
                    return new ErrorResponse("Either edge ({a,b}) or faceIndex parameter is required.");

                int faceIndex = faceIndexToken.ReadScalar<int>();
                var allFaces = (System.Collections.IList)GetFacesArray(pbMesh);
                if (faceIndex < 0 || faceIndex >= allFaces.Count)
                    return new ErrorResponse($"Face index {faceIndex} out of range (0-{allFaces.Count - 1}).");

                var face = allFaces[faceIndex];

                // InsertVertexInFace(ProBuilderMesh mesh, Face face, Vector3 point)
                var insertMethod = _appendElementsType.GetMethod(
                    "InsertVertexInFace",
                    BindingFlags.Static | BindingFlags.Public,
                    null,
                    new[] { _proBuilderMeshType, _faceType, typeof(Vector3) },
                    null
                );

                if (insertMethod == null)
                    return new ErrorResponse("AppendElements.InsertVertexInFace method not found.");

                Undo.RegisterCompleteObjectUndo(pbMesh, "Insert Vertex");
                insertMethod.Invoke(null, new object[] { pbMesh, face, point });
            }

            RefreshMesh(pbMesh);

            return new SuccessResponse(
                "Inserted vertex",
                new
                {
                    point = new[] { point.x, point.y, point.z },
                    vertexCount = GetVertexCount(pbMesh),
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        private static object AppendVerticesToEdge(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "edgeIndices", "edge_indices", "edges", "count");

            if (_appendElementsType == null)
                return new ErrorResponse("AppendElements type not found.");

            int count = props["count"]?.ReadScalar<int?>() ?? 1;

            int edgeCount;
            Array edgeArray;
            try
            {
                edgeArray = ResolveEdges(pbMesh, props, out edgeCount);
            }
            catch (Exception ex)
            {
                return new ErrorResponse(ex.Message);
            }

            var typedList = ToTypedEdgeList(edgeArray);
            var listType = typeof(IList<>).MakeGenericType(_edgeType);
            if (LegacyMesh)
                InvokeLegacyEdit(
                    _vertexEditingType,
                    "AppendVerticesToEdge",
                    new[] { _proBuilderMeshType, listType, typeof(int), typeof(List<>).MakeGenericType(_edgeType).MakeByRefType() },
                    new object[] { pbMesh, typedList, count, null },
                    3,
                    pbMesh,
                    "Append Vertices to Edge"
                );
            else
            {
                var appendMethod = _appendElementsType.GetMethod("AppendVerticesToEdge", new[] { _proBuilderMeshType, listType, typeof(int) });
                if (appendMethod == null)
                    return new ErrorResponse("AppendElements.AppendVerticesToEdge method not found.");
                Undo.RegisterCompleteObjectUndo(pbMesh, "Append Vertices to Edge");
                appendMethod.Invoke(null, new object[] { pbMesh, typedList, count });
            }
            RefreshMesh(pbMesh);

            return new SuccessResponse(
                $"Inserted {count} point(s) on {edgeCount} edge(s)",
                new
                {
                    edgesModified = edgeCount,
                    pointsPerEdge = count,
                    vertexCount = GetVertexCount(pbMesh),
                    faceCount = GetFaceCount(pbMesh),
                }
            );
        }

        // =====================================================================
        // Selection
        // =====================================================================

        private static object SelectFaces(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(
                @params,
                "direction",
                "tolerance",
                "growFrom",
                "grow_from",
                "growAngle",
                "grow_angle",
                "floodFrom",
                "flood_from",
                "floodAngle",
                "flood_angle",
                "loopFrom",
                "loop_from",
                "ring"
            );

            var allFaces = GetFacesArray(pbMesh);
            var facesList = (System.Collections.IList)allFaces;
            var selectedSet = new HashSet<int>();
            var selectedIndices = new List<int>();
            Dictionary<object, int> faceLookup = null;
            int indexedFaceCount = 0;

            // Selection by direction
            var directionStr = props["direction"]?.ToString();
            if (!string.IsNullOrEmpty(directionStr))
            {
                float tolerance = props["tolerance"]?.ReadScalar<float?>() ?? 0.7f;
                Vector3 targetDir;
                switch (directionStr.ToLowerInvariant())
                {
                    case "up":
                    case "top":
                        targetDir = Vector3.up;
                        break;
                    case "down":
                    case "bottom":
                        targetDir = Vector3.down;
                        break;
                    case "forward":
                    case "front":
                        targetDir = Vector3.forward;
                        break;
                    case "back":
                    case "backward":
                        targetDir = Vector3.back;
                        break;
                    case "left":
                        targetDir = Vector3.left;
                        break;
                    case "right":
                        targetDir = Vector3.right;
                        break;
                    default:
                        return new ErrorResponse($"Unknown direction '{directionStr}'. Valid: up/down/forward/back/left/right");
                }

                for (int i = 0; i < facesList.Count; i++)
                {
                    var normal = ComputeFaceNormal(pbMesh, facesList[i]);
                    if (Vector3.Dot(normal, targetDir) > tolerance)
                    {
                        selectedSet.Add(i);
                        selectedIndices.Add(i);
                    }
                }
            }

            // Grow selection from existing faces
            var growFromToken = props["growFrom"] ?? props["grow_from"];
            var growAngle = props["growAngle"]?.ReadScalar<float?>() ?? props["grow_angle"]?.ReadScalar<float?>() ?? -1f;
            if (growFromToken != null)
            {
                if (_elementSelectionType == null)
                    return new ErrorResponse("ProBuilder grow selection is unavailable.");
                var seedFaces = GetFacesByIndices(pbMesh, growFromToken);
                var seedList = ToTypedFaceList(seedFaces);

                var growMethod = _elementSelectionType
                    .GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "GrowSelection" && m.GetParameters().Length == 3);

                if (growMethod == null)
                    return new ErrorResponse("ProBuilder grow selection is unavailable.");
                AddSelectedFaces(growMethod.Invoke(null, new object[] { pbMesh, seedList, growAngle }));
            }

            // Flood selection from existing faces
            var floodFromToken = props["floodFrom"] ?? props["flood_from"];
            var floodAngle = props["floodAngle"]?.ReadScalar<float?>() ?? props["flood_angle"]?.ReadScalar<float?>() ?? 15f;
            if (floodFromToken != null)
            {
                if (_elementSelectionType == null)
                    return new ErrorResponse("ProBuilder flood selection is unavailable.");
                var seedFaces = GetFacesByIndices(pbMesh, floodFromToken);
                var seedList = ToTypedFaceList(seedFaces);

                var floodMethod = _elementSelectionType
                    .GetMethods(BindingFlags.Static | BindingFlags.Public)
                    .FirstOrDefault(m => m.Name == "FloodSelection" && m.GetParameters().Length == 3);

                if (floodMethod == null)
                    return new ErrorResponse("ProBuilder flood selection is unavailable.");
                AddSelectedFaces(floodMethod.Invoke(null, new object[] { pbMesh, seedList, floodAngle }));
            }

            // Loop/ring selection
            var loopFromToken = props["loopFrom"] ?? props["loop_from"];
            bool ring = props["ring"]?.ReadScalar<bool?>() ?? false;
            if (loopFromToken != null)
            {
                var seedFaces = GetFacesByIndices(pbMesh, loopFromToken);
                var faceArrayType = Array.CreateInstance(_faceType, 0).GetType();

                var loopType = LegacyMesh ? LegacyOperation("FaceLoop") : _elementSelectionType;
                var loopMethod = loopType?.GetMethod("GetFaceLoop", new[] { _proBuilderMeshType, faceArrayType, typeof(bool) })
                    ?? (ring ? null : loopType?.GetMethod("GetFaceLoop", new[] { _proBuilderMeshType, faceArrayType }));
                if (loopMethod == null)
                    return new ErrorResponse("ProBuilder does not support the requested face loop or ring selection.");
                object[] args = loopMethod.GetParameters().Length == 3 ? new object[] { pbMesh, seedFaces, ring } : new object[] { pbMesh, seedFaces };
                AddSelectedFaces(loopMethod.Invoke(null, args));
            }

            void AddSelectedFaces(object result)
            {
                if (!(result is System.Collections.IEnumerable faces))
                    throw new InvalidOperationException("ProBuilder did not return the requested face selection.");
                foreach (var face in faces)
                {
                    int index = IndexOfFace(facesList, face, ref faceLookup, ref indexedFaceCount);
                    if (index >= 0 && selectedSet.Add(index))
                        selectedIndices.Add(index);
                }
            }

            selectedIndices.Sort();

            return new SuccessResponse(
                $"Selected {selectedIndices.Count} face(s)",
                new
                {
                    faceIndices = selectedIndices,
                    count = selectedIndices.Count,
                    totalFaces = facesList.Count,
                }
            );
        }

        private static int IndexOfFace(System.Collections.IList facesList, object face, ref Dictionary<object, int> lookup, ref int indexedFaceCount)
        {
            if (face == null)
            {
                for (int i = 0; i < facesList.Count; i++)
                    if (facesList[i] == null)
                        return i;
                return -1;
            }

            lookup ??= new Dictionary<object, int>(FaceReferenceComparer.Instance);
            if (lookup.TryGetValue(face, out int existingIndex))
                return existingIndex;

            // Index only as far as needed, preserving the first occurrence of each reference.
            while (indexedFaceCount < facesList.Count)
            {
                int index = indexedFaceCount++;
                var candidate = facesList[index];
                if (candidate != null && !lookup.ContainsKey(candidate))
                    lookup.Add(candidate, index);
                if (ReferenceEquals(candidate, face))
                    return index;
            }
            return -1;
        }

#if UNITY_7000_0_OR_NEWER
        [Unity.Scripting.LifecycleManagement.NoAutoStaticsCleanup]
#endif
        private sealed class FaceReferenceComparer : IEqualityComparer<object>
        {
            internal static readonly FaceReferenceComparer Instance = new FaceReferenceComparer();

            public new bool Equals(object left, object right) => ReferenceEquals(left, right);

            public int GetHashCode(object value) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(value);
        }

        // =====================================================================
        // UV & Materials
        // =====================================================================

        private static object SetFaceMaterial(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices", "materialPath", "material_path");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            string materialPath = props["materialPath"]?.ToString() ?? props["material_path"]?.ToString();
            if (string.IsNullOrEmpty(materialPath))
                return new ErrorResponse("materialPath parameter is required.");

            var material = AssetDatabase.LoadAssetAtPath<Material>(
                AssetPathUtility.GetAssetReferencePath(materialPath, allowPackages: true, allowBuiltIn: true)
            );
            if (material == null)
                return new ErrorResponse($"Material not found at path: {materialPath}");

            var setMaterialMethod = _proBuilderMeshType.GetMethod(LegacyMesh ? "SetFaceMaterial" : "SetMaterial", BindingFlags.Instance | BindingFlags.Public);

            if (setMaterialMethod == null)
                return new ErrorResponse("SetMaterial method not found on ProBuilderMesh.");

            Undo.RegisterCompleteObjectUndo(pbMesh, "Set Face Material");
            if (pbMesh.gameObject.TryGetComponent(out MeshRenderer meshRenderer))
                Undo.RegisterCompleteObjectUndo(meshRenderer, "Set Face Material");
            setMaterialMethod.Invoke(pbMesh, new object[] { faces, material });

            // Before RefreshMesh, compact renderer materials to only those referenced by faces.
            // ProBuilder's SetMaterial adds new materials to the renderer array but doesn't
            // remove unused ones, causing "more materials than submeshes" warnings.
            if (meshRenderer != null && !LegacyMesh)
            {
                var allFacesList = (System.Collections.IList)GetFacesArray(pbMesh);
                var submeshIndexProp = _faceType.GetProperty("submeshIndex");
                var currentMats = meshRenderer.sharedMaterials;

                var usedIndices = new SortedSet<int>();
                foreach (var f in allFacesList)
                    usedIndices.Add((int)submeshIndexProp.GetValue(f));

                if (usedIndices.Count < currentMats.Length)
                {
                    var remap = new Dictionary<int, int>();
                    var newMats = new Material[usedIndices.Count];
                    int newIdx = 0;
                    foreach (int oldIdx in usedIndices)
                    {
                        newMats[newIdx] = oldIdx < currentMats.Length ? currentMats[oldIdx] : material;
                        remap[oldIdx] = newIdx;
                        newIdx++;
                    }

                    foreach (var f in allFacesList)
                    {
                        int si = (int)submeshIndexProp.GetValue(f);
                        if (remap.TryGetValue(si, out int mapped) && mapped != si)
                            submeshIndexProp.SetValue(f, mapped);
                    }

                    meshRenderer.sharedMaterials = newMats;
                }
            }

            RefreshMesh(pbMesh);

            return new SuccessResponse($"Set material on {faces.Length} face(s)", new { facesModified = faces.Length, materialPath });
        }

        private static object SetFaceColor(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices", "color", "skipMaterialSwap", "skip_material_swap");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            var colorToken = ToolParams.RequireValue(props, "color");
            var color = VectorParsing.ParseColor(colorToken) ?? throw new ArgumentException("'color' must be a valid color.");
            bool skipSwap = props["skipMaterialSwap"]?.ReadScalar<bool?>() ?? props["skip_material_swap"]?.ReadScalar<bool?>() ?? false;

            var setColorMethod = _proBuilderMeshType.GetMethod("SetFaceColor", BindingFlags.Instance | BindingFlags.Public);

            if (setColorMethod == null)
                return new ErrorResponse("SetFaceColor method not found.");

            var renderer = pbMesh.GetComponent<Renderer>();
            if (!skipSwap && RendererHelpers.RequiresSavedMaterial(renderer) && VertexColorReplacement(renderer.sharedMaterial) != null)
                return new ErrorResponse("Prefab renderers require a saved vertex color material. Assign it first or use skipMaterialSwap.");
            var current = renderer != null ? renderer.sharedMaterial : null;
            var shader = LegacyMesh && !skipSwap ? VertexColorReplacement(current) : null;
            var materialProperty = shader != null ? _faceType.GetProperty("material") : null;
            object[] slotFaces = null;
            if (shader != null)
            {
                if (materialProperty?.CanWrite != true)
                    return new ErrorResponse("The installed ProBuilder package cannot update face materials.");
                slotFaces = ((System.Collections.IList)GetFacesArray(pbMesh))
                    .Cast<object>()
                    .Where(face => LegacyFaceMaterial(materialProperty, face) == current)
                    .ToArray();
                if (slotFaces.Length == 0)
                    return new ErrorResponse("The renderer's first material is not bound to any native ProBuilder face.");
            }

            Undo.RegisterCompleteObjectUndo(pbMesh, "Set Face Color");
            if (shader != null)
                Undo.RegisterCompleteObjectUndo(renderer, "Set Face Color Material");
            foreach (var face in faces)
                setColorMethod.Invoke(pbMesh, new object[] { face, color });

            if (slotFaces != null)
            {
                var replacement = RenderPipelineUtility.GetOrCreateVertexColorMaterial(shader);
                foreach (object face in slotFaces)
                    materialProperty.SetValue(face, replacement);
            }

            RefreshMesh(pbMesh);
            if (!LegacyMesh && !skipSwap && renderer != null)
                shader = VertexColorReplacement(renderer.sharedMaterial);
            if (shader != null)
            {
                if (!LegacyMesh)
                {
                    Undo.RegisterCompleteObjectUndo(renderer, "Set Face Color Material");
                    renderer.sharedMaterial = RenderPipelineUtility.GetOrCreateVertexColorMaterial(shader);
                }
                PrefabUtility.RecordPrefabInstancePropertyModifications(renderer);
                EditorUtility.SetDirty(renderer);
            }

            return new SuccessResponse(
                $"Set color on {faces.Length} face(s)",
                new { facesModified = faces.Length, color = new[] { color.r, color.g, color.b, color.a } }
            );
        }

        private static Shader VertexColorReplacement(Material current)
        {
            if (current == null || current.shader == null || !current.shader.name.Contains("Standard"))
                return null;
            var shader = Shader.Find("ProBuilder/Standard Vertex Color");
            if (shader == null)
                shader = Shader.Find("ProBuilder/Diffuse Vertex Color");
            if (shader == null)
                shader = Shader.Find("Sprites/Default");
            return shader != current.shader ? shader : null;
        }

        private static object SetFaceUVs(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "faceIndices", "face_indices", "scale", "offset", "rotation", "flipU", "flip_u", "flipV", "flip_v");
            var faces = GetFacesByIndices(pbMesh, props["faceIndices"] ?? props["face_indices"]);

            var uvProperty = _faceType.GetProperty("uv");
            if (uvProperty == null)
                return new ErrorResponse("Face.uv property not found.");

            var autoUnwrapType = uvProperty.PropertyType;

            // Resolve reflection members once outside the loop
            var scaleField = autoUnwrapType.GetField("scale") ?? (MemberInfo)autoUnwrapType.GetProperty("scale");
            var offsetField = autoUnwrapType.GetField("offset") ?? (MemberInfo)autoUnwrapType.GetProperty("offset");
            var rotField = autoUnwrapType.GetField("rotation") ?? (MemberInfo)autoUnwrapType.GetProperty("rotation");
            var flipUField = autoUnwrapType.GetField("flipU") ?? (MemberInfo)autoUnwrapType.GetProperty("flipU");
            var flipVField = autoUnwrapType.GetField("flipV") ?? (MemberInfo)autoUnwrapType.GetProperty("flipV");

            var scaleToken = props["scale"];
            var offsetToken = props["offset"];
            var rotationToken = props["rotation"];
            var flipUToken = props["flipU"] ?? props["flip_u"];
            var flipVToken = props["flipV"] ?? props["flip_v"];

            if (
                !uvProperty.CanWrite
                || (scaleToken != null && scaleField == null)
                || (offsetToken != null && offsetField == null)
                || (rotationToken != null && rotField == null)
                || (flipUToken != null && flipUField == null)
                || (flipVToken != null && flipVField == null)
            )
                return new ErrorResponse("The installed ProBuilder package cannot write the requested UV settings.");

            Vector2? scale = null;
            if (scaleToken != null && scaleField != null)
            {
                var values = PropertyConversion.ConvertTo<float[]>(scaleToken);
                if (values == null || values.Length == 0)
                    return new ErrorResponse("scale must contain at least one numeric value.");
                scale = new Vector2(values[0], values.Length > 1 ? values[1] : values[0]);
            }
            Vector2? offset = null;
            if (offsetToken != null && offsetField != null)
            {
                var values = PropertyConversion.ConvertTo<float[]>(offsetToken);
                if (values == null || values.Length == 0)
                    return new ErrorResponse("offset must contain at least one numeric value.");
                offset = new Vector2(values[0], values.Length > 1 ? values[1] : 0f);
            }
            float? rotation = rotationToken != null && rotField != null ? rotationToken.ReadScalar<float>() : (float?)null;
            bool? flipU = flipUToken != null && flipUField != null ? flipUToken.ReadScalar<bool>() : (bool?)null;
            bool? flipV = flipVToken != null && flipVField != null ? flipVToken.ReadScalar<bool>() : (bool?)null;

            Undo.RegisterCompleteObjectUndo(pbMesh, "Set Face UVs");
            foreach (var face in faces)
            {
                var uvSettings = uvProperty.GetValue(face);

                if (scale.HasValue)
                    SetUVSetting(scaleField, uvSettings, scale.Value);
                if (offset.HasValue)
                    SetUVSetting(offsetField, uvSettings, offset.Value);
                if (rotation.HasValue)
                    SetUVSetting(rotField, uvSettings, rotation.Value);
                if (flipU.HasValue)
                    SetUVSetting(flipUField, uvSettings, flipU.Value);
                if (flipV.HasValue)
                    SetUVSetting(flipVField, uvSettings, flipV.Value);

                uvProperty.SetValue(face, uvSettings);
            }

            var refreshUVMethod = _proBuilderMeshType.GetMethod("RefreshUV", BindingFlags.Instance | BindingFlags.Public);
            if (refreshUVMethod != null)
            {
                var allFaces = GetFacesArray(pbMesh);
                refreshUVMethod.Invoke(pbMesh, new[] { allFaces });
            }

            RefreshMesh(pbMesh);

            return new SuccessResponse($"Set UV parameters on {faces.Length} face(s)", new { facesModified = faces.Length });
        }

        private static void SetUVSetting(MemberInfo member, object settings, object value)
        {
            if (member is FieldInfo field)
                field.SetValue(settings, value);
            else if (member is PropertyInfo property)
                property.SetValue(settings, value);
        }

        // =====================================================================
        // Query
        // =====================================================================

        private static object GetMeshInfo(JObject @params)
        {
            var pbMesh = RequireProBuilderMesh(@params);
            var props = ExtractProperties(@params, "include");
            var include = ToolParams.Choice(props["include"], "include", "summary", "summary", "faces", "edges", "all");

            var allFaces = GetFacesArray(pbMesh);
            var facesList = (System.Collections.IList)allFaces;

            var renderer = pbMesh.gameObject.GetComponent<MeshRenderer>();
            Bounds bounds = renderer != null ? renderer.bounds : new Bounds();

            var materials = new List<string>();
            if (renderer != null)
            {
                foreach (var mat in renderer.sharedMaterials)
                    materials.Add(mat != null ? mat.name : "(none)");
            }

            var data = new Dictionary<string, object>
            {
                ["gameObjectName"] = pbMesh.gameObject.name,
                ["instanceId"] = pbMesh.gameObject.GetInstanceIDCompat(),
                ["faceCount"] = GetFaceCount(pbMesh),
                ["vertexCount"] = GetVertexCount(pbMesh),
                ["bounds"] = new
                {
                    center = new[] { bounds.center.x, bounds.center.y, bounds.center.z },
                    size = new[] { bounds.size.x, bounds.size.y, bounds.size.z },
                },
                ["materials"] = materials,
            };

            System.Collections.IList positionsListFaces = null;
            if (include == "faces" || include == "all")
            {
                var positionsPropFaces = PositionsProperty;
                positionsListFaces = positionsPropFaces?.GetValue(pbMesh) as System.Collections.IList;
                var indexesPropFaces = IndicesProperty;
                var smGroupProp = _faceType.GetProperty("smoothingGroup");
                var manualUVProp = _faceType.GetProperty("manualUV");

                var faceDetails = new List<object>();
                for (int i = 0; i < facesList.Count && i < 100; i++)
                {
                    var face = facesList[i];
                    var smGroup = smGroupProp?.GetValue(face);
                    var manualUV = manualUVProp?.GetValue(face) ?? _faceType.GetField("manualUV")?.GetValue(face);
                    Vector3 normal;
                    Vector3 center;
                    if (positionsListFaces != null && indexesPropFaces != null)
                    {
                        var indexes = indexesPropFaces.GetValue(face) as System.Collections.IList;
                        normal = ComputeFaceNormalFromSnapshot(pbMesh, positionsListFaces, indexes);
                        center =
                            indexes != null
                                ? ComputeFaceCenterFromSnapshot(pbMesh, positionsListFaces, indexes)
                                : ComputeFaceCenter(pbMesh, face, positionsListFaces, indexesPropFaces);
                    }
                    else
                    {
                        normal = ComputeFaceNormal(pbMesh, face, positionsListFaces, indexesPropFaces);
                        center = ComputeFaceCenter(pbMesh, face, positionsListFaces, indexesPropFaces);
                    }
                    var direction = ClassifyDirection(normal);

                    faceDetails.Add(
                        new
                        {
                            index = i,
                            smoothingGroup = smGroup,
                            manualUV = manualUV,
                            normal = new[] { Round(normal.x), Round(normal.y), Round(normal.z) },
                            center = new[] { Round(center.x), Round(center.y), Round(center.z) },
                            direction,
                        }
                    );
                }
                data["faces"] = faceDetails;
                data["truncated"] = facesList.Count > 100;
            }

            if (include == "edges" || include == "all")
            {
                var uniqueEdges = CollectUniqueEdgesFromFaces(pbMesh, facesList);

                // Get vertex positions for enriched edge data
                var positions = positionsListFaces as IList<Vector3>;
                if (positions == null)
                {
                    var positionsProp = PositionsProperty;
                    positions = positionsProp?.GetValue(pbMesh) as IList<Vector3>;
                }

                var edgeDetails = new List<object>();
                for (int i = 0; i < uniqueEdges.Count && i < 200; i++)
                {
                    var edge = uniqueEdges[i];
                    int vertA = GetEdgeVertexA(edge);
                    int vertB = GetEdgeVertexB(edge);

                    var edgeInfo = new Dictionary<string, object>
                    {
                        ["index"] = i,
                        ["vertexA"] = vertA,
                        ["vertexB"] = vertB,
                    };

                    // Include world-space positions for each endpoint
                    if (positions != null)
                    {
                        if (vertA >= 0 && vertA < positions.Count)
                        {
                            var posA = pbMesh.transform.TransformPoint(positions[vertA]);
                            edgeInfo["positionA"] = new[] { Round(posA.x), Round(posA.y), Round(posA.z) };
                        }
                        if (vertB >= 0 && vertB < positions.Count)
                        {
                            var posB = pbMesh.transform.TransformPoint(positions[vertB]);
                            edgeInfo["positionB"] = new[] { Round(posB.x), Round(posB.y), Round(posB.z) };
                        }
                    }

                    edgeDetails.Add(edgeInfo);
                }
                data["edges"] = edgeDetails;
                data["edgeCount"] = uniqueEdges.Count;
                data["edgesTruncated"] = uniqueEdges.Count > 200;
            }

            return new SuccessResponse("ProBuilder mesh info", data);
        }

        private static Vector3 ComputeFaceNormal(Component pbMesh, object face, System.Collections.IList positions = null, PropertyInfo indexesProp = null)
        {
            if (positions == null)
            {
                var positionsProp = PositionsProperty;
                positions = positionsProp?.GetValue(pbMesh) as System.Collections.IList;
            }
            if (indexesProp == null)
                indexesProp = IndicesProperty;
            var indexes = indexesProp?.GetValue(face) as System.Collections.IList;

            return ComputeFaceNormalFromSnapshot(pbMesh, positions, indexes);
        }

        private static Vector3 ComputeFaceNormalFromSnapshot(Component pbMesh, System.Collections.IList positions, System.Collections.IList indexes)
        {
            if (positions == null || indexes == null || indexes.Count < 3)
                return Vector3.up;

            var p0 = (Vector3)positions[(int)indexes[0]];
            var p1 = (Vector3)positions[(int)indexes[1]];
            var p2 = (Vector3)positions[(int)indexes[2]];

            var localNormal = Vector3.Cross(p1 - p0, p2 - p0).normalized;
            return pbMesh.transform.rotation * localNormal;
        }

        private static Vector3 ComputeFaceCenter(Component pbMesh, object face, System.Collections.IList positions = null, PropertyInfo indexesProp = null)
        {
            if (positions == null)
            {
                var positionsProp = PositionsProperty;
                positions = positionsProp?.GetValue(pbMesh) as System.Collections.IList;
            }
            if (indexesProp == null)
                indexesProp = IndicesProperty;
            var indexes = indexesProp?.GetValue(face) as System.Collections.IList;

            return ComputeFaceCenterFromSnapshot(pbMesh, positions, indexes);
        }

        private static Vector3 ComputeFaceCenterFromSnapshot(Component pbMesh, System.Collections.IList positions, System.Collections.IList indexes)
        {
            if (positions == null || indexes == null || indexes.Count == 0)
                return pbMesh.transform.position;

            var sum = Vector3.zero;
            foreach (int idx in indexes)
                sum += (Vector3)positions[idx];

            var localCenter = sum / indexes.Count;
            return pbMesh.transform.TransformPoint(localCenter);
        }

        private static string ClassifyDirection(Vector3 normal)
        {
            var dirs = new (Vector3 dir, string label)[]
            {
                (Vector3.up, "top"),
                (Vector3.down, "bottom"),
                (Vector3.forward, "front"),
                (Vector3.back, "back"),
                (Vector3.left, "left"),
                (Vector3.right, "right"),
            };

            foreach (var (dir, label) in dirs)
            {
                if (Vector3.Dot(normal, dir) > 0.7f)
                    return label;
            }
            return null;
        }

        internal static float Round(float v) => (float)Math.Round(v, 4);

        private static object ConvertToProBuilder(JObject @params)
        {
            var go = FindTarget(@params);
            if (go == null)
                return new ErrorResponse("Target GameObject not found.");

            var existingPB = GetProBuilderMesh(go);
            if (existingPB != null)
                return new ErrorResponse($"GameObject '{go.name}' already has a ProBuilderMesh component.");

            var meshFilter = go.GetComponent<MeshFilter>();
            if (meshFilter == null || meshFilter.sharedMesh == null)
                return new ErrorResponse($"GameObject '{go.name}' does not have a MeshFilter with a valid mesh.");

            if (_meshImporterType == null)
                return new ErrorResponse("MeshImporter type not found.");

            var pbMesh = ImportProBuilderMesh(go, meshFilter);

            return new SuccessResponse(
                $"Converted '{go.name}' to ProBuilder",
                new
                {
                    gameObjectName = go.name,
                    faceCount = GetFaceCount(pbMesh),
                    vertexCount = GetVertexCount(pbMesh),
                }
            );
        }
    }
}
