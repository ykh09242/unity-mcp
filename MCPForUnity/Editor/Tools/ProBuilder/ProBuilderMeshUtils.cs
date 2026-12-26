using System;
using System.Collections.Generic;
using System.Reflection;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Runtime.Helpers;
using Newtonsoft.Json.Linq;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Tools.ProBuilder
{
    internal static class ProBuilderMeshUtils
    {
        internal static JObject Observe(Component mesh)
        {
            try
            {
                var values = new JObject { ["instance_id"] = mesh.GetInstanceIDCompat() };
                using var serialized = new SerializedObject(mesh);
                using var positions = serialized.FindProperty(ManageProBuilder.LegacyMesh ? "_vertices" : "m_Positions");
                using var faces = serialized.FindProperty(ManageProBuilder.LegacyMesh ? "_quads" : "m_Faces");
                bool complete = positions != null && positions.isArray && faces != null && faces.isArray;
                if (complete)
                {
                    values["vertex_count"] = positions.arraySize;
                    values["face_count"] = faces.arraySize;
                }
                var findings = new JArray();
                int invalid = 0,
                    degenerate = 0,
                    nonfinite = 0,
                    work = 0;
                var used = new HashSet<int>();
                if (complete && (positions.arraySize > 8192 || faces.arraySize > 512))
                    complete = false;
                if (complete)
                {
                    for (int i = 0; i < positions.arraySize; i++)
                    {
                        Vector3 value = positions.GetArrayElementAtIndex(i).vector3Value;
                        if (!Finite(value))
                            nonfinite++;
                    }
                    for (int face = 0; face < faces.arraySize; face++)
                    {
                        using var entry = faces.GetArrayElementAtIndex(face);
                        using var indices = entry.FindPropertyRelative(ManageProBuilder.LegacyMesh ? "_indices" : "m_Indexes");
                        if (indices == null || !indices.isArray || indices.arraySize > 16384 - work)
                        {
                            complete = false;
                            break;
                        }
                        work += indices.arraySize;
                        if (indices.arraySize % 3 != 0)
                            invalid++;
                        for (int index = 0; index + 2 < indices.arraySize; index += 3)
                        {
                            int a = indices.GetArrayElementAtIndex(index).intValue,
                                b = indices.GetArrayElementAtIndex(index + 1).intValue,
                                c = indices.GetArrayElementAtIndex(index + 2).intValue;
                            if (a < 0 || b < 0 || c < 0 || a >= positions.arraySize || b >= positions.arraySize || c >= positions.arraySize)
                            {
                                invalid++;
                                continue;
                            }
                            used.Add(a);
                            used.Add(b);
                            used.Add(c);
                            Vector3 first = positions.GetArrayElementAtIndex(a).vector3Value,
                                second = positions.GetArrayElementAtIndex(b).vector3Value,
                                third = positions.GetArrayElementAtIndex(c).vector3Value;
                            if (Vector3.Cross(second - first, third - first).sqrMagnitude < 4e-12f)
                                degenerate++;
                        }
                    }
                    if (complete && used.Count < positions.arraySize)
                        findings.Add(new JObject { ["code"] = "unused_vertices", ["count"] = positions.arraySize - used.Count });
                }
                if (invalid > 0)
                    findings.Add(new JObject { ["code"] = "invalid_triangle_indices", ["count"] = invalid });
                if (degenerate > 0)
                    findings.Add(new JObject { ["code"] = "degenerate_triangles", ["count"] = degenerate });
                if (nonfinite > 0)
                    findings.Add(new JObject { ["code"] = "nonfinite_vertices", ["count"] = nonfinite });
                values["index_entries_checked"] = work;
                return PostEditVerification.Summary("exact_probuilder_mesh; max8192_vertices_512_faces_16384_indices", values, findings, complete);
            }
            catch
            {
                return PostEditVerification.Unavailable("exact_probuilder_mesh", "observation_unavailable");
            }
        }

        private static bool Finite(Vector3 value) =>
            !(
                float.IsNaN(value.x)
                || float.IsNaN(value.y)
                || float.IsNaN(value.z)
                || float.IsInfinity(value.x)
                || float.IsInfinity(value.y)
                || float.IsInfinity(value.z)
            );

        private static void MovePivot(Transform target, Vector3 position)
        {
            var children = new List<(Transform child, Vector3 position)>();
            foreach (Transform child in target)
            {
                Undo.RecordObject(child, "Preserve Child Position");
                children.Add((child, child.position));
            }
            target.position = position;
            foreach (var item in children)
            {
                item.child.position = item.position;
                if (PrefabUtility.IsPartOfPrefabInstance(item.child))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(item.child);
            }
            if (PrefabUtility.IsPartOfPrefabInstance(target))
                PrefabUtility.RecordPrefabInstancePropertyModifications(target);
        }

        internal static object CenterPivot(JObject @params)
        {
            var pbMesh = ManageProBuilder.RequireProBuilderMesh(@params);

            var positionsProp = ManageProBuilder.PositionsProperty;
            var positions = positionsProp?.GetValue(pbMesh) as System.Collections.IList;
            if (positions == null || positions.Count == 0)
                return new ErrorResponse("Could not read vertex positions.");

            // Compute local-space bounds center
            var min = (Vector3)positions[0];
            var max = min;
            foreach (Vector3 pos in positions)
            {
                min = Vector3.Min(min, pos);
                max = Vector3.Max(max, pos);
            }
            var localCenter = (min + max) * 0.5f;

            if (localCenter.sqrMagnitude < 0.0001f)
                return new SuccessResponse("Pivot is already centered", new { offset = new[] { 0f, 0f, 0f } });

            Undo.RecordObject(pbMesh, "Center Pivot");
            Undo.RecordObject(pbMesh.transform, "Center Pivot");

            // Offset all vertices by -localCenter
            var newPositions = new Vector3[positions.Count];
            for (int i = 0; i < positions.Count; i++)
                newPositions[i] = (Vector3)positions[i] - localCenter;

            // Set positions via property setter
            SetVertexPositions(pbMesh, newPositions);

            // Move transform to compensate
            var worldOffset = pbMesh.transform.TransformVector(localCenter);
            MovePivot(pbMesh.transform, pbMesh.transform.position + worldOffset);

            ManageProBuilder.RefreshMesh(pbMesh);
            if (PrefabUtility.IsPartOfPrefabInstance(pbMesh))
                PrefabUtility.RecordPrefabInstancePropertyModifications(pbMesh);

            return new SuccessResponse(
                "Pivot centered to mesh bounds center",
                new
                {
                    offset = new[] { Round(localCenter.x), Round(localCenter.y), Round(localCenter.z) },
                    newPosition = new[] { Round(pbMesh.transform.position.x), Round(pbMesh.transform.position.y), Round(pbMesh.transform.position.z) },
                }
            );
        }

        internal static object FreezeTransform(JObject @params)
        {
            var pbMesh = ManageProBuilder.RequireProBuilderMesh(@params);

            var positionsProp = ManageProBuilder.PositionsProperty;
            var positions = positionsProp?.GetValue(pbMesh) as System.Collections.IList;
            if (positions == null || positions.Count == 0)
                return new ErrorResponse("Could not read vertex positions.");

            var faces = ManageProBuilder.GetFacesByIndices(pbMesh, null);
            var faceType = ManageProBuilder._faceType;
            var manual = faceType.GetProperty("manualUV");
            var field = faceType.GetField("manualUV");
            var scale = pbMesh.transform.localScale;
            bool flip = (scale.x < 0) ^ (scale.y < 0) ^ (scale.z < 0);
            var reverse = faceType.GetMethod(ManageProBuilder.LegacyMesh ? "ReverseIndices" : "Reverse", Type.EmptyTypes);
            if ((manual?.CanWrite != true && field == null) || (flip && reverse == null))
                return new ErrorResponse("This ProBuilder version cannot preserve face orientation and UVs while freezing.");
            Undo.RecordObject(pbMesh, "Freeze Transform");
            Undo.RecordObject(pbMesh.transform, "Freeze Transform");

            // Preserve world-space geometry while resetting this transform.
            var worldPositions = new Vector3[positions.Count];
            for (int i = 0; i < positions.Count; i++)
                worldPositions[i] = pbMesh.transform.TransformPoint((Vector3)positions[i]);

            // Reset transform
            pbMesh.transform.SetPositionAndRotation(Vector3.zero, Quaternion.identity);
            pbMesh.transform.localScale = Vector3.one;

            // A parent can leave the reset transform's world matrix nonidentity.
            for (int i = 0; i < worldPositions.Length; i++)
                worldPositions[i] = pbMesh.transform.InverseTransformPoint(worldPositions[i]);

            foreach (var face in faces)
            {
                if (manual?.CanWrite == true)
                    manual.SetValue(face, true);
                else
                    field.SetValue(face, true);
                if (flip)
                    reverse.Invoke(face, null);
            }
            SetVertexPositions(pbMesh, worldPositions);

            ManageProBuilder.RefreshMesh(pbMesh);

            return new SuccessResponse(
                "Transform frozen into vertex data. Children follow the reset transform.",
                new { vertexCount = worldPositions.Length, reversedFaces = flip }
            );
        }

        internal static object ValidateMesh(JObject @params)
        {
            var pbMesh = ManageProBuilder.RequireProBuilderMesh(@params);

            var positionsProp = ManageProBuilder.PositionsProperty;
            var positions = positionsProp?.GetValue(pbMesh) as System.Collections.IList;
            var allFaces = ManageProBuilder.GetFacesArray(pbMesh);
            var facesList = (System.Collections.IList)allFaces;

            int degenerateCount = 0;
            var indexesProp = ManageProBuilder.IndicesProperty;

            var usedVertices = new HashSet<int>();
            if (indexesProp != null)
            {
                foreach (var face in facesList)
                {
                    var indexes = indexesProp.GetValue(face) as System.Collections.IList;
                    if (indexes == null)
                        continue;

                    if (positions != null)
                    {
                        // Check triangles in groups of 3.
                        for (int i = 0; i + 2 < indexes.Count; i += 3)
                        {
                            var p0 = (Vector3)positions[(int)indexes[i]];
                            var p1 = (Vector3)positions[(int)indexes[i + 1]];
                            var p2 = (Vector3)positions[(int)indexes[i + 2]];

                            var area = Vector3.Cross(p1 - p0, p2 - p0).magnitude * 0.5f;
                            if (area < 1e-6f)
                                degenerateCount++;
                        }
                    }

                    foreach (int idx in indexes)
                        usedVertices.Add(idx);
                }
            }

            int totalVertices = positions?.Count ?? 0;
            int unusedVertices = totalVertices - usedVertices.Count;

            var issues = new List<string>();
            if (degenerateCount > 0)
                issues.Add($"{degenerateCount} degenerate triangle(s)");
            if (unusedVertices > 0)
                issues.Add($"{unusedVertices} unused vertex/vertices");

            return new SuccessResponse(
                issues.Count == 0 ? "Mesh is clean" : $"Found {issues.Count} issue type(s)",
                new
                {
                    healthy = issues.Count == 0,
                    faceCount = facesList.Count,
                    vertexCount = totalVertices,
                    degenerateTriangles = degenerateCount,
                    unusedVertices,
                    issues,
                }
            );
        }

        internal static object SetPivot(JObject @params)
        {
            var pbMesh = ManageProBuilder.RequireProBuilderMesh(@params);
            var props = ManageProBuilder.ExtractProperties(@params, "position", "worldPosition", "world_position");

            var posToken = props["position"] ?? props["worldPosition"] ?? props["world_position"];
            if (posToken == null)
                return new ErrorResponse("position parameter is required ([x,y,z] in world space).");

            var parsedPosition = VectorParsing.ParseVector3(posToken);
            if (!parsedPosition.HasValue)
                return new ErrorResponse("position must be a valid vector ([x,y,z] or {x,y,z}) in world space.");
            var worldPosition = parsedPosition.Value;

            // SetPivot moves the transform without moving the geometry visually.
            // We need to offset vertex positions by the inverse of the transform change.
            var positionsProp = ManageProBuilder.PositionsProperty;
            var positions = positionsProp?.GetValue(pbMesh) as System.Collections.IList;
            if (positions == null || positions.Count == 0)
                return new ErrorResponse("Could not read vertex positions.");

            Undo.RecordObject(pbMesh, "Set Pivot");
            Undo.RecordObject(pbMesh.transform, "Set Pivot");

            // Calculate delta in local space
            var worldDelta = worldPosition - pbMesh.transform.position;
            var localDelta = pbMesh.transform.InverseTransformVector(worldDelta);

            // Offset all vertices by -localDelta to keep them in place visually
            var newPositions = new Vector3[positions.Count];
            for (int i = 0; i < positions.Count; i++)
                newPositions[i] = (Vector3)positions[i] - localDelta;

            SetVertexPositions(pbMesh, newPositions);

            // Move transform to new pivot position
            MovePivot(pbMesh.transform, worldPosition);

            ManageProBuilder.RefreshMesh(pbMesh);
            if (PrefabUtility.IsPartOfPrefabInstance(pbMesh))
                PrefabUtility.RecordPrefabInstancePropertyModifications(pbMesh);

            return new SuccessResponse(
                "Pivot set to world position",
                new { position = new[] { Round(worldPosition.x), Round(worldPosition.y), Round(worldPosition.z) } }
            );
        }

        internal static bool CanSetPositions() => ManageProBuilder.PositionsProperty?.CanWrite == true || PositionsSetter() != null;

        private static MethodInfo PositionsSetter() =>
            ManageProBuilder._proBuilderMeshType.GetMethod(ManageProBuilder.LegacyMesh ? "SetVertices" : "SetPositions", new[] { typeof(Vector3[]) });

        internal static void SetVertexPositions(Component pbMesh, Vector3[] positions)
        {
            var positionsProp = ManageProBuilder.PositionsProperty;
            if (positionsProp != null && positionsProp.CanWrite)
                positionsProp.SetValue(pbMesh, new List<Vector3>(positions));
            else
                PositionsSetter().Invoke(pbMesh, new object[] { positions });
        }

        internal static object RepairMesh(JObject @params)
        {
            var pbMesh = ManageProBuilder.RequireProBuilderMesh(@params);
            MethodInfo removeMethod = GetRepairMethod(ManageProBuilder._meshValidationType, ManageProBuilder._proBuilderMeshType);
            PropertyInfo triangleCount = ManageProBuilder._proBuilderMeshType.GetProperty("triangleCount", BindingFlags.Instance | BindingFlags.Public);
            if (removeMethod == null || triangleCount?.PropertyType != typeof(int) || triangleCount.GetMethod == null)
                return new ErrorResponse(
                    "Unsupported ProBuilder mesh repair API. A recognized RemoveDegenerateTriangles signature and triangleCount are required."
                );

            int before = (int)triangleCount.GetValue(pbMesh);
            Undo.RecordObject(pbMesh, "Repair Mesh");
            bool changed;
            try
            {
                object result = removeMethod.Invoke(null, removeMethod.GetParameters().Length == 1 ? new object[] { pbMesh } : new object[] { pbMesh, null });
                changed = result is bool modified ? modified : result is int[] removed && removed.Length > 0;
            }
            catch (TargetInvocationException exception)
            {
                return new ErrorResponse(
                    $"ProBuilder mesh repair failed: {exception.InnerException?.Message ?? exception.Message}. Inspect the mesh before retrying; the package may have changed it."
                );
            }

            // ProBuilder 6.1.4 returns a bool and its optional list contains removed vertex
            // indices. Neither value measures the number of triangles removed.
            int repaired = before - (int)triangleCount.GetValue(pbMesh);
            if (ManageProBuilder.LegacyMesh)
                repaired /= 3; // pb_Object.triangleCount counts triangle indices.

            if (changed || repaired > 0)
                ManageProBuilder.RefreshMesh(pbMesh);

            return new SuccessResponse(
                repaired > 0 ? $"Repaired {repaired} degenerate triangle(s)"
                    : changed ? "Repaired mesh; no degenerate triangles removed"
                    : "No repairs needed",
                new
                {
                    degenerateTrianglesRemoved = repaired,
                    faceCount = ManageProBuilder.GetFaceCount(pbMesh),
                    vertexCount = ManageProBuilder.GetVertexCount(pbMesh),
                }
            );
        }

        internal static MethodInfo GetRepairMethod(Type validationType, Type meshType)
        {
            MethodInfo method = validationType?.GetMethod(
                "RemoveDegenerateTriangles",
                BindingFlags.Static | BindingFlags.Public,
                null,
                new[] { meshType, typeof(List<int>) },
                null
            );
            if (method?.ReturnType == typeof(bool))
                return method;
            method = validationType?.GetMethod("RemoveDegenerateTriangles", new[] { meshType, typeof(int[]).MakeByRefType() });
            if (method?.ReturnType == typeof(bool) && method.GetParameters()[1].IsOut)
                return method;
            method = validationType?.GetMethod("RemoveDegenerateTriangles", new[] { meshType });
            return method?.ReturnType == typeof(int[]) ? method : null;
        }

        private static float Round(float v) => ManageProBuilder.Round(v);
    }
}
