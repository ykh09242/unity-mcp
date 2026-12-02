using System;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Helpers;
using UnityEditor;

namespace MCPForUnity.Editor.Tools
{
    internal static class AssetMoveOperation
    {
        internal static object Apply(AssetMoveRequest request, Func<string, string, string> move = null)
        {
            if (string.IsNullOrEmpty(request.Path))
                return new ErrorResponse("'path' is required for move/rename.");
            if (string.IsNullOrEmpty(request.Destination))
                return new ErrorResponse("'destination' path is required for move/rename.");

            string sourcePath = AssetPathUtility.GetContainedAssetPath(request.Path);
            string destPath = AssetPathUtility.GetContainedAssetPath(request.Destination);

            if (!ManageAsset.AssetExists(sourcePath))
                return new ErrorResponse($"Source asset not found at path: {sourcePath}");

            try
            {
                var consentError = ManageAsset.RequireScriptConsent(sourcePath, destPath);
                if (consentError != null)
                    return consentError;
                move ??= AssetDatabase.MoveAsset;
                using var folders = new AssetFolderScope();
                folders.EnsureParentDirectory(destPath);
                bool caseRename =
                    sourcePath != destPath
                    && string.Equals(sourcePath, destPath, StringComparison.OrdinalIgnoreCase)
                    && Path.GetDirectoryName(sourcePath) == Path.GetDirectoryName(destPath);
                string error = caseRename ? MoveWithNewCasing(sourcePath, destPath, move) : Move(sourcePath, destPath, move);
                if (!string.IsNullOrEmpty(error))
                    return new ErrorResponse($"Failed to move/rename asset from '{sourcePath}' to '{destPath}': {error}");
                folders.Complete();
                return ManageAsset.SavedAssetResponse(destPath, $"Asset moved/renamed from '{sourcePath}' to '{destPath}'.");
            }
            catch (Exception e)
            {
                return new ErrorResponse($"Error moving/renaming asset '{sourcePath}': {e.Message}");
            }
        }

        private static string Move(string source, string destination, Func<string, string, string> move)
        {
            AssetPathUtility.GetFullAssetPath(source);
            if (AssetPathUtility.IsAssetDestinationOccupied(destination))
                return $"An asset already exists at the destination path: {destination}";
            string error = AssetDatabase.ValidateMoveAsset(source, destination);
            if (!string.IsNullOrEmpty(error))
                return error;
            AssetPathUtility.GetFullAssetPath(source);
            AssetPathUtility.GetFullAssetPath(destination);
            AssetSearchSnapshots.Invalidate();
            return move(source, destination);
        }

        private static string MoveWithNewCasing(string source, string destination, Func<string, string, string> move)
        {
            string guid = AssetDatabase.AssetPathToGUID(source, AssetPathToGUIDOptions.OnlyExistingAssets);
            if (string.IsNullOrEmpty(guid) || AssetDatabase.GUIDToAssetPath(guid) != source)
                return "A case-only rename requires the imported source's current path and spelling.";
            string fullDestination = AssetPathUtility.GetFullAssetPath(destination);
            if (HasExactEntry(fullDestination) || HasExactEntry(fullDestination + ".meta"))
                return $"The destination spelling is already occupied: {destination}";

            // Unity can treat two spellings as the same asset even on case-sensitive filesystems.
            // Use a sibling with the same extension so each native move has an unambiguous destination.
            string temporary = source.Substring(0, source.LastIndexOf('/') + 1) + "mcp-rename-" + Guid.NewGuid().ToString("N") + Path.GetExtension(source);
            string error;
            try
            {
                error = Move(source, temporary, move);
                if (string.IsNullOrEmpty(error) && AssetDatabase.GUIDToAssetPath(guid) == temporary)
                    error = Move(temporary, destination, move);
            }
            catch (Exception ex)
            {
                error = ex.Message;
            }

            string current = AssetDatabase.GUIDToAssetPath(guid);
            if (current == destination && HasExactEntry(fullDestination))
                return null;
            if (string.IsNullOrEmpty(error))
                error = $"Could not verify the requested spelling for asset {guid}.";
            if (current == source)
                return error;
            if (current != temporary)
                return $"{error} Inspect asset {guid} at '{current}' before retrying.";
            // Never clobber an entry created by an importer or a concurrent filesystem change.
            try
            {
                string rollback = Move(temporary, source, move);
                if (string.IsNullOrEmpty(rollback) && AssetDatabase.GUIDToAssetPath(guid) == source)
                    return error;
                error += $" Could not restore the source: {rollback}";
            }
            catch (Exception ex)
            {
                error += $" Could not restore the source: {ex.Message}";
            }
            return $"{error} Inspect asset {guid} at '{AssetDatabase.GUIDToAssetPath(guid)}' before retrying.";
        }

        private static bool HasExactEntry(string fullPath)
        {
            string name = Path.GetFileName(fullPath);
            return Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(fullPath), name).Any(entry => Path.GetFileName(entry) == name);
        }
    }
}
