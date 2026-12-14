using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Services;
using MCPForUnity.External.Tommy;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Helpers
{
    internal static class CodexHome
    {
        internal static string Resolve() =>
            Resolve(Environment.GetEnvironmentVariable("CODEX_HOME"), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        internal static string Resolve(string inheritedHome, string userHome)
        {
            string root = string.IsNullOrWhiteSpace(inheritedHome) ? Path.Combine(userHome, ".codex") : inheritedHome;
            if (root == "~")
                root = userHome;
            else if (root.StartsWith("~/", StringComparison.Ordinal) || root.StartsWith("~\\", StringComparison.Ordinal))
                root = Path.Combine(userHome, root.Substring(2));
            // An explicit home must never silently fall back to another profile.
            return Path.GetFullPath(root);
        }

        internal static string SkillInstallPath(string root) => Path.Combine(root, "skills", "unity-mcp-skill");
    }

    /// <summary>
    /// Codex CLI specific configuration helpers. Handles TOML snippet
    /// generation and lightweight parsing so Codex can join the auto-setup
    /// flow alongside JSON-based clients.
    /// </summary>
    public static class CodexConfigHelper
    {
        public static string BuildCodexServerBlock(string uvPath)
        {
            var table = new TomlTable();
            var mcpServers = new TomlTable();
            var unityMCP = new TomlTable();

            // Check transport preference
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;

            if (useHttpTransport)
            {
                // HTTP mode: Use url field
                string httpUrl = HttpEndpointUtility.GetMcpRpcUrl();
                unityMCP["url"] = new TomlString { Value = httpUrl };
                AddHttpAuthHeaders(unityMCP);
            }
            else
            {
                // Stdio mode: Use command and args
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();

                unityMCP["command"] = uvxPath;

                var args = new TomlArray();
                foreach (var arg in ConfigJsonBuilder.BuildUvxArgs(uvxPath, null, packageName))
                {
                    args.Add(new TomlString { Value = arg });
                }

                unityMCP["args"] = args;

                // Add Windows-specific environment configuration for stdio mode
                var platformService = MCPServiceLocator.Platform;
                if (platformService.IsWindows())
                {
                    var envTable = new TomlTable { IsInline = true };
                    envTable["SystemRoot"] = new TomlString { Value = platformService.GetSystemRoot() };
                    unityMCP["env"] = envTable;
                }

                // Allow extra time for uvx to download packages on first run
                unityMCP["startup_timeout_sec"] = new TomlInteger { Value = 300 };
            }

            mcpServers["unityMCP"] = unityMCP;
            table["mcp_servers"] = mcpServers;

            using var writer = new StringWriter();
            table.WriteTo(writer);
            return writer.ToString();
        }

        public static string UpsertCodexServerBlock(string existingToml, string uvPath) => UpsertCodexServerBlock(existingToml, uvPath, null);

        internal static string UpsertCodexServerBlock(string existingToml, string uvPath, ClientConfigurationInputs inputs)
        {
            var root = TryParseToml(existingToml);
            if (root == null && !string.IsNullOrWhiteSpace(existingToml))
                throw new FormatException("Existing Codex configuration is invalid TOML.");
            root ??= new TomlTable();

            var mcpServers = GetOrCreateTable(root, "mcp_servers", "mcp_servers");
            var unityMcp = FlattenDottedKeys(GetOrCreateTable(mcpServers, "unityMCP", "mcp_servers.unityMCP"));
            // Refuse malformed nested settings rather than erase user configuration.
            ValidateNestedSettings(unityMcp);

            bool useHttpTransport = inputs?.UseHttp ?? EditorConfigurationCache.Instance.UseHttpTransport;

            // Codex rejects fields belonging to the other transport. Refuse custom
            // settings rather than discard them or serialize an unusable configuration.
            var incompatibleKeys = useHttpTransport
                ? new[] { "env_vars", "cwd", "bearer_token" }
                : new[] { "bearer_token_env_var", "bearer_token", "http_headers_helper", "env_http_headers", "oauth", "oauth_resource", "auth" };
            bool managedHelper = IsManagedHttpHelper(unityMcp);
            foreach (var key in incompatibleKeys)
            {
                if (key == "http_headers_helper" && managedHelper)
                    continue;
                if (unityMcp.TryGetNode(key, out _))
                    throw IncompatibleTransportSetting(key, useHttpTransport);
            }
            if (useHttpTransport && unityMcp.TryGetNode("env", out var envNode))
            {
                if (((TomlTable)envNode).Keys.Any(key => key != "SystemRoot"))
                    throw IncompatibleTransportSetting("env", true);
                unityMcp.Delete("env");
            }
            if (
                !useHttpTransport
                && unityMcp.TryGetNode("http_headers", out var existingHeaders)
                && ((TomlTable)existingHeaders).Keys.Any(key => !IsManagedAuthHeader(key))
            )
                throw IncompatibleTransportSetting("http_headers", false);

            if (useHttpTransport)
            {
                ValidateHttpAuthentication(unityMcp, managedHelper);
            }

            var generated = inputs == null ? CreateUnityMcpTable(uvPath) : CreateCapturedTable(inputs);
            if (
                useHttpTransport
                && (
                    TryGetTable(unityMcp, "http_headers", out var customHeaders) && customHeaders.Keys.Any(key => !IsManagedAuthHeader(key))
                    || TryGetTable(unityMcp, "env_http_headers", out var envHeaders) && envHeaders.Keys.Any()
                    || new[] { "bearer_token_env_var", "oauth", "oauth_resource", "auth" }.Any(unityMcp.HasKey)
                )
            )
                HttpEndpointUtility.RequireSameAuthenticationOrigin(GetTomlString(unityMcp, "url"), GetTomlString(generated, "url"));
            if (managedHelper)
                unityMcp.Delete("http_headers_helper");
            unityMcp.Delete(useHttpTransport ? "command" : "url");
            if (useHttpTransport)
                unityMcp.Delete("args");

            // Header names are case-insensitive; remove only credentials generated by us.
            if (unityMcp.TryGetNode("http_headers", out var headersNode))
            {
                var headers = (TomlTable)headersNode;
                foreach (var key in headers.Keys.Where(IsManagedAuthHeader).ToArray())
                    headers.Delete(key);
            }
            foreach (var key in generated.Keys)
            {
                if (key == "env" || key == "http_headers")
                {
                    var destination = GetOrCreateTable(unityMcp, key, "mcp_servers.unityMCP." + key);
                    foreach (var entry in ((TomlTable)generated[key]).RawTable)
                        destination[entry.Key] = entry.Value;
                }
                else if (key != "startup_timeout_sec" || !unityMcp.TryGetNode(key, out _))
                    unityMcp[key] = generated[key];
            }
            if (unityMcp.TryGetNode("http_headers", out headersNode) && !((TomlTable)headersNode).Keys.Any())
                unityMcp.Delete("http_headers");

            string document = existingToml ?? "";
            var current = OwnedEntry(document);
            if (current != null && SameToml(current, unityMcp))
                return document;
            return ReplaceOwnedEntry(document, unityMcp);
        }

        public static bool TryParseCodexServer(string toml, out string command, out string[] args)
        {
            return TryParseCodexServer(toml, out command, out args, out _);
        }

        internal static string RemoveCodexServerBlock(string document)
        {
            if (string.IsNullOrWhiteSpace(document))
                return document;
            var expected = TryParseToml(document) ?? throw new FormatException("Existing Codex configuration is invalid TOML; it was not changed.");
            bool found = false;
            foreach (string container in new[] { "mcp_servers", "mcpServers" })
            {
                if (!expected.TryGetNode(container, out var node))
                    continue;
                if (node is not TomlTable servers)
                    throw new FormatException($"Codex {container} must be a table; configuration was not changed.");
                if (!servers.TryGetNode("unityMCP", out var owned))
                    continue;
                if (owned is not TomlTable)
                    throw new FormatException($"Codex {container}.unityMCP must be a table; configuration was not changed.");
                // Explicit unregister owns this exact reserved entry, including its customized
                // fields. Custom server names and shared token files are never owned by it.
                servers.Delete("unityMCP");
                if (!servers.Keys.Any())
                    expected.Delete(container);
                found = true;
            }
            if (!found)
                return document;

            foreach (string container in new[] { "mcp_servers", "mcpServers" })
                if (TryEditInlineServer(document, container, null, out string inlineRemoved))
                    document = inlineRemoved;
            var removals = new List<(int start, int length)>();
            var context = new List<string>();
            foreach (var range in TomlStatements(document))
            {
                string statement = document.Substring(range.start, range.length);
                string trimmed = statement.TrimStart();
                if (trimmed.Length == 0 || trimmed.StartsWith("#", StringComparison.Ordinal))
                    continue;
                List<string> path;
                if (trimmed[0] == '[')
                {
                    path = TomlKeyPath(statement, true);
                    context = path;
                }
                else
                {
                    int separator = KeySeparator(statement);
                    path = new List<string>(context);
                    path.AddRange(TomlKeyPath(statement.Substring(0, separator) + " = 0", false));
                }
                if (path.Count >= 2 && (path[0] == "mcp_servers" || path[0] == "mcpServers") && path[1] == "unityMCP")
                    removals.Add(range);
            }
            string updated = document;
            foreach (var range in removals.OrderByDescending(range => range.start))
                updated = updated.Remove(range.start, range.length);
            var actual = TryParseToml(updated) ?? (string.IsNullOrWhiteSpace(updated) ? new TomlTable() : null);
            if (actual != null)
                foreach (string container in new[] { "mcp_servers", "mcpServers" })
                    if (actual.TryGetNode(container, out var node) && node is TomlTable empty && !empty.Keys.Any())
                        actual.Delete(container);
            if (actual == null || !SameToml(expected, actual))
                throw new FormatException(
                    "Codex unityMCP uses a TOML layout that cannot be removed without changing neighboring settings. "
                        + "Remove only that entry manually or expand it into [mcp_servers.unityMCP]; configuration was not changed."
                );
            return updated;
        }

        private static void ValidateNestedSettings(TomlTable unityMcp)
        {
            ValidateOptionalTable(unityMcp, "env", "mcp_servers.unityMCP.env");
            ValidateOptionalTable(unityMcp, "http_headers", "mcp_servers.unityMCP.http_headers");
        }

        private static void ValidateHttpAuthentication(TomlTable unityMcp, bool managedHelper)
        {
            ValidateOptionalTable(unityMcp, "env_http_headers", "mcp_servers.unityMCP.env_http_headers");
            if (
                (unityMcp.TryGetNode("http_headers_helper", out _) && !managedHelper)
                || (TryGetTable(unityMcp, "env_http_headers", out var envHeaders) && envHeaders.Keys.Any(IsManagedAuthHeader))
            )
                throw new FormatException("Custom Codex HTTP authentication is preserved. " + "Update it manually before using automatic configuration.");
        }

        internal static void ValidatePreviewConfiguration(string document)
        {
            var owned = OwnedEntry(document);
            if (owned == null)
                return;
            ValidateNestedSettings(owned);
            ValidateHttpAuthentication(owned, IsManagedHttpHelper(owned));
        }

        internal static TomlTable ParseConfiguration(string document) =>
            TryParseToml(document) ?? (string.IsNullOrWhiteSpace(document) ? new TomlTable() : throw new FormatException());

        internal static TomlTable OwnedEntry(string document)
        {
            var root = ParseConfiguration(document);
            if (root.TryGetNode("mcpServers", out var legacy) && legacy is TomlTable legacyTable && legacyTable.HasKey("unityMCP"))
                throw new ConfigurationLayoutException();
            if (!root.TryGetNode("mcp_servers", out var node))
                return null;
            if (node is not TomlTable servers)
                throw new FormatException();
            if (!servers.TryGetNode("unityMCP", out var owned))
                return null;
            return FlattenDottedKeys(owned as TomlTable ?? throw new FormatException());
        }

        /// <summary>
        /// Tommy stores a dotted key's depth relative to the table that declared it, so a
        /// table written on its own skips every dotted leaf. Reset the depth before writing it.
        /// </summary>
        internal static T FlattenDottedKeys<T>(T node)
            where T : TomlNode
        {
            node.CollapseLevel = 0;
            if (node is TomlTable table)
                foreach (var child in table.RawTable.Values)
                    FlattenDottedKeys(child);
            else if (node is TomlArray array)
                foreach (var child in array.RawArray)
                    FlattenDottedKeys(child);
            return node;
        }

        // Return the delimiter outside quoted strings and nested tables/arrays in an inline table.
        private static int InlineDelimiter(string text, int start)
        {
            int depth = 0;
            char quote = '\0';
            bool triple = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (c == '\\' && quote == '"')
                    {
                        i++;
                        continue;
                    }
                    if (c == quote && (!triple || i + 2 < text.Length && text[i + 1] == quote && text[i + 2] == quote))
                    {
                        if (triple)
                        {
                            i += 2;
                            for (int extra = 0; extra < 2 && i + 1 < text.Length && text[i + 1] == quote; extra++)
                                i++;
                        }
                        quote = '\0';
                    }
                    continue;
                }
                if (c == '\'' || c == '"')
                {
                    quote = c;
                    triple = i + 2 < text.Length && text[i + 1] == c && text[i + 2] == c;
                    if (triple)
                        i += 2;
                }
                else if (c == '#')
                {
                    while (i + 1 < text.Length && text[i + 1] != '\n')
                        i++;
                }
                else if (c == '{' || c == '[')
                    depth++;
                else if (c == '}' || c == ']')
                {
                    if (depth == 0)
                        return i;
                    depth--;
                }
                else if (c == ',' && depth == 0)
                    return i;
            }
            throw new ConfigurationLayoutException();
        }

        private static bool TryEditInlineServer(string document, string container, TomlTable desired, out string result)
        {
            result = document;
            var section = new List<string>();
            foreach (var range in TomlStatements(document))
            {
                string statement = document.Substring(range.start, range.length);
                string line = statement.TrimStart();
                if (line.Length == 0 || line[0] == '#')
                    continue;
                if (line[0] == '[')
                {
                    section = TomlKeyPath(statement, true);
                    continue;
                }
                int equals = KeySeparator(statement);
                var path = section.Concat(TomlKeyPath(statement.Substring(0, equals) + " = 0", false)).ToArray();
                int open = equals + 1;
                while (open < statement.Length && char.IsWhiteSpace(statement[open]))
                    open++;
                if (open >= statement.Length || statement[open] != '{' || path.Length == 0 || path[0] != container)
                    continue;
                if (path.Length == 2 && path[1] == "unityMCP")
                {
                    int end = InlineDelimiter(statement, open + 1);
                    while (statement[end] == ',')
                        end = InlineDelimiter(statement, end + 1);
                    if (desired == null)
                        result = document.Remove(range.start, string.IsNullOrWhiteSpace(statement.Substring(end + 1)) ? range.length : end + 1);
                    else
                        result = document.Remove(range.start + open, end - open + 1).Insert(range.start + open, desired.ToInlineToml());
                    return true;
                }
                if (path.Length != 1)
                    continue;
                var members = new List<string>();
                int memberStart = open + 1;
                bool found = false;
                for (; ; )
                {
                    int end = InlineDelimiter(statement, memberStart);
                    string member = statement.Substring(memberStart, end - memberStart);
                    if (!string.IsNullOrWhiteSpace(member))
                    {
                        int separator = KeySeparator(member);
                        var keys = TomlKeyPath(member.Substring(0, separator) + " = 0", false);
                        if (keys[0] != "unityMCP")
                            members.Add(member);
                        else
                        {
                            if (!found && desired != null)
                            {
                                int first = memberStart + separator + 1,
                                    last = end;
                                while (first < last && char.IsWhiteSpace(statement[first]))
                                    first++;
                                while (last > first && char.IsWhiteSpace(statement[last - 1]))
                                    last--;
                                string prefix =
                                    keys.Count == 1
                                        ? statement.Substring(memberStart, first - memberStart)
                                        : member.Substring(0, member.Length - member.TrimStart().Length) + "unityMCP = ";
                                members.Add(prefix + desired.ToInlineToml() + statement.Substring(last, end - last));
                            }
                            found = true;
                        }
                    }
                    if (statement[end] == '}')
                    {
                        if (!found && desired == null)
                            return false;
                        if (!found)
                        {
                            result = document.Insert(range.start + end, (members.Count == 0 ? "" : ", ") + "unityMCP = " + desired.ToInlineToml());
                            return true;
                        }
                        int first = range.start + open + 1;
                        result = document.Remove(first, end - open - 1).Insert(first, string.Join(",", members));
                        return true;
                    }
                    memberStart = end + 1;
                }
            }
            return false;
        }

        private static bool TryReplayChange(string before, string after, string onto, Func<string, bool> valid, out string candidate)
        {
            candidate = null;
            int prefix = 0,
                suffix = 0;
            while (prefix < before.Length && prefix < after.Length && before[prefix] == after[prefix])
                prefix++;
            while (suffix < before.Length - prefix && suffix < after.Length - prefix && before[before.Length - 1 - suffix] == after[after.Length - 1 - suffix])
                suffix++;
            // A moved owned field can leave a neighboring assignment with only one stable side.
            for (int context = 256; context >= 0; context = context == 0 ? -1 : context / 2)
            {
                int left = Math.Max(0, prefix - context),
                    right = Math.Min(before.Length, before.Length - suffix + context);
                foreach (var (from, to) in new[] { (left, right), (left, before.Length - suffix), (prefix, right) }.Distinct())
                {
                    string old = before.Substring(from, to - from);
                    if (old.Length == 0)
                        continue;
                    int at = onto.IndexOf(old, StringComparison.Ordinal);
                    if (at < 0 || onto.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0)
                        continue;
                    string proposed = onto.Remove(at, old.Length).Insert(at, after.Substring(from, after.Length - (before.Length - to) - from));
                    if (!valid(proposed))
                        continue;
                    candidate = proposed;
                    return true;
                }
            }
            return false;
        }

        private static bool TryReplayStatements(string written, string document, string original, Func<string, bool> valid, out string restored)
        {
            restored = null;
            var before = TomlStatements(written).Select(s => written.Substring(s.start, s.length)).ToArray();
            var after = TomlStatements(document).Select(s => document.Substring(s.start, s.length)).ToArray();
            if (after.Length < before.Length)
                return false;
            var locations = TomlStatements(original).ToLookup(s => original.Substring(s.start, s.length), StringComparer.Ordinal);
            var edits = new Dictionary<int, (int length, string text)>();
            for (int i = 0; i < before.Length; i++)
            {
                if (before[i] == after[i])
                    continue;
                var matches = locations[before[i]].Take(2).ToArray();
                if (matches.Length != 1 || edits.ContainsKey(matches[0].start))
                    return false;
                edits.Add(matches[0].start, (matches[0].length, after[i]));
            }
            var candidate = new System.Text.StringBuilder(original);
            foreach (var edit in edits.OrderByDescending(e => e.Key))
                candidate.Remove(edit.Key, edit.Value.length).Insert(edit.Key, edit.Value.text);
            foreach (string statement in after.Skip(before.Length))
                candidate.Append(statement);
            string replayed = candidate.ToString();
            if (!valid(replayed))
                return false;
            restored = replayed;
            return true;
        }

        internal static string RestoreOwnedSource(string document, string original, string written)
        {
            if (document == written)
                return original;
            var expected = ParseConfiguration(ReplaceOwnedEntry(document, OwnedEntry(original)));
            void StripEmptyRoot(TomlTable table)
            {
                if (table.TryGetNode("mcp_servers", out var node) && node is TomlTable empty && !empty.Keys.Any())
                    table.Delete("mcp_servers");
            }
            StripEmptyRoot(expected);
            bool Valid(string proposed)
            {
                var actual = string.IsNullOrWhiteSpace(proposed) ? new TomlTable() : TryParseToml(proposed);
                if (actual == null)
                    return false;
                StripEmptyRoot(actual);
                return SameToml(actual, expected);
            }
            // For interior edits, parsing alone cannot identify the owner of comments or whitespace.
            bool ValidReplay(string proposed) =>
                Valid(proposed) && string.Equals(ReplaceOwnedEntry(proposed, OwnedEntry(written)), document, StringComparison.Ordinal);
            if (document.StartsWith(written, StringComparison.Ordinal))
            {
                string suffix = document.Substring(written.Length);
                string separator =
                    original.Length > 0
                    && !original.EndsWith("\n", StringComparison.Ordinal)
                    && suffix.Length > 0
                    && written.EndsWith("\n", StringComparison.Ordinal)
                        ? (written.EndsWith("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n")
                        : "";
                string restored = original + separator + suffix;
                if (Valid(restored))
                    return restored;
            }
            if (document.EndsWith(written, StringComparison.Ordinal))
            {
                string restored = document.Substring(0, document.Length - written.Length) + original;
                if (Valid(restored))
                    return restored;
            }
            if (
                TryReplayStatements(written, document, original, ValidReplay, out var candidate)
                || TryReplayChange(written, document, original, ValidReplay, out candidate)
                || TryReplayChange(written, original, document, ValidReplay, out candidate)
            )
                return candidate;
            throw new ConfigurationLayoutException();
        }

        private static bool TryUpdateOwnedStatements(string document, TomlTable current, TomlTable desired, out string updated)
        {
            updated = document;
            if (current == null)
                return false;
            HashSet<string> Differences(TomlTable before, TomlTable after) =>
                new HashSet<string>(
                    before.Keys.Concat(after.Keys).Where(key => !before.HasKey(key) || !after.HasKey(key) || !SameToml(before[key], after[key]))
                );
            string newline = document.Contains("\r\n") ? "\r\n" : "\n";
            string Fields(TomlTable table, HashSet<string> keys, string prefix) =>
                string.Concat(
                    table
                        .Keys.Where(keys.Contains)
                        .Select(key => prefix + new TomlString { Value = key }.ToInlineToml() + " = " + table[key].ToInlineToml() + newline)
                );
            var changed = Differences(current, desired);
            var nested = new Dictionary<string, HashSet<string>>();
            var edits = new List<(int start, int length, string text)>();
            var context = new List<string>();
            int anchor = -1;
            string prefix = "",
                heading = "";
            foreach (var range in TomlStatements(document))
            {
                string statement = document.Substring(range.start, range.length);
                string trimmed = statement.TrimStart();
                if (trimmed.Length == 0 || trimmed[0] == '#')
                    continue;
                bool header = trimmed[0] == '[';
                var path = header
                    ? TomlKeyPath(statement, true)
                    : context.Concat(TomlKeyPath(statement.Substring(0, KeySeparator(statement)) + " = 0", false)).ToList();
                if (header)
                    context = path;
                if (path.Count < 2 || path[0] != "mcp_servers" || path[1] != "unityMCP")
                    continue;
                if (header && path.Count == 2)
                {
                    anchor = range.start + range.length;
                    prefix = heading = "";
                    continue;
                }
                if (path.Count < 3)
                    continue;
                string key = path[2];
                if (anchor < 0)
                {
                    if (header)
                    {
                        anchor = range.start;
                        heading = "[mcp_servers.unityMCP]" + newline;
                    }
                    else if (context.Count <= 2)
                    {
                        anchor = changed.Contains(key) ? range.start : range.start + range.length;
                        prefix = string.Concat(path.Take(2).Skip(context.Count).Select(part => part + "."));
                    }
                }
                if (
                    !header
                    && path.Count == 3
                    && changed.Contains(key)
                    && current.TryGetNode(key, out var existing)
                    && existing is TomlTable prior
                    && desired.TryGetNode(key, out var replacement)
                    && replacement is TomlTable nextTable
                )
                {
                    // Extend a single inline table without serializing its existing members or trailing comment.
                    var added = Differences(prior, nextTable);
                    if (added.All(field => !prior.HasKey(field)))
                    {
                        int start = KeySeparator(statement) + 1;
                        while (start < statement.Length && char.IsWhiteSpace(statement[start]))
                            start++;
                        if (start < statement.Length && statement[start] == '{')
                        {
                            int end = InlineDelimiter(statement, start + 1);
                            while (statement[end] == ',')
                                end = InlineDelimiter(statement, end + 1);
                            while (end > start + 1 && char.IsWhiteSpace(statement[end - 1]))
                                end--;
                            string extra = string.Join(
                                ", ",
                                nextTable
                                    .Keys.Where(added.Contains)
                                    .Select(field => new TomlString { Value = field }.ToInlineToml() + " = " + nextTable[field].ToInlineToml())
                            );
                            edits.Add((range.start + end, 0, (prior.Keys.Any() ? ", " : "") + extra));
                            changed.Remove(key);
                            continue;
                        }
                    }
                }
                if (
                    ((header && path.Count == 3) || (!header && path.Count > 3 && context.Count <= 2))
                    && changed.Contains(key)
                    && current.TryGetNode(key, out var previous)
                    && previous is TomlTable oldTable
                    && desired.TryGetNode(key, out var next)
                    && next is TomlTable newTable
                )
                {
                    var differences = Differences(oldTable, newTable);
                    nested[key] = differences;
                    changed.Remove(key);
                    string childPrefix = header
                        ? ""
                        : string.Concat(path.Take(3).Skip(context.Count).Select(part => new TomlString { Value = part }.ToInlineToml() + "."));
                    string fields = Fields(newTable, differences, childPrefix);
                    if (fields.Length > 0)
                        edits.Add((header ? range.start + range.length : range.start, 0, fields));
                    if (!header && differences.Contains(path[3]))
                        edits.Add((range.start, range.length, ""));
                }
                else if (changed.Contains(key) || path.Count > 3 && nested.TryGetValue(key, out var children) && children.Contains(path[3]))
                    edits.Add((range.start, range.length, ""));
            }
            if (anchor < 0)
                return false;
            string additions = Fields(desired, changed, prefix);
            if (additions.Length != 0)
                edits.Add((anchor, 0, heading + additions));
            foreach (var edit in edits.OrderByDescending(edit => edit.start).ThenByDescending(edit => edit.length))
            {
                string content = edit.text;
                // Only complete statement insertions need a separator at an unterminated EOF.
                if (content.EndsWith("\n", StringComparison.Ordinal) && edit.start > 0 && document[edit.start - 1] != '\n')
                    content = newline + content;
                updated = updated.Remove(edit.start, edit.length).Insert(edit.start, content);
            }
            return true;
        }

        internal static string ReplaceOwnedEntry(string document, TomlTable desired)
        {
            document ??= "";
            var expected = ParseConfiguration(document);
            OwnedEntry(document);
            string remainder;
            bool inline = TryEditInlineServer(document, "mcp_servers", desired, out remainder);
            if (!inline && desired != null)
                inline = TryUpdateOwnedStatements(document, OwnedEntry(document), desired, out remainder);
            if (!inline)
                remainder = RemoveCodexServerBlock(document);
            if (desired != null)
            {
                if (!inline)
                {
                    using var writer = new StringWriter();
                    desired.IsInline = false;
                    desired.WriteTo(writer, "mcp_servers.unityMCP");
                    // Follow the document's line endings and do not start a new file with a blank line.
                    string newline = document != null && document.Contains("\r\n") ? "\r\n" : "\n";
                    string block = writer.ToString().Replace("\r\n", "\n").Replace("\n", newline);
                    bool needsNewline = remainder.Length != 0 && !remainder.EndsWith("\n", StringComparison.Ordinal);
                    remainder += (needsNewline ? newline : "") + block;
                }
                GetOrCreateTable(expected, "mcp_servers", "mcp_servers")["unityMCP"] = desired;
            }
            else if (expected.TryGetNode("mcp_servers", out var node) && node is TomlTable servers)
            {
                servers.Delete("unityMCP");
                if (!servers.Keys.Any())
                    expected.Delete("mcp_servers");
            }
            var actual = ParseConfiguration(remainder);
            if (actual.TryGetNode("mcp_servers", out var empty) && empty is TomlTable table && !table.Keys.Any())
                actual.Delete("mcp_servers");
            if (!SameToml(expected, actual))
                throw new ConfigurationLayoutException();
            return remainder;
        }

        private static TomlTable CreateCapturedTable(ClientConfigurationInputs inputs)
        {
            var table = new TomlTable();
            if (inputs.UseHttp)
            {
                table["url"] = inputs.Endpoint;
                if (!inputs.Remote)
                    table["http_headers_helper"] = inputs.LocalHelperCommand;
                else if (inputs.Headers.Count != 0)
                {
                    var headers = new TomlTable { IsInline = true };
                    foreach (var pair in inputs.Headers)
                        headers[pair.Key] = pair.Value;
                    table["http_headers"] = headers;
                }
            }
            else
            {
                table["command"] = inputs.Command;
                var args = new TomlArray();
                foreach (string arg in inputs.Args)
                    args.Add(new TomlString { Value = arg });
                table["args"] = args;
                if (!string.IsNullOrEmpty(inputs.SystemRoot))
                {
                    var env = new TomlTable { IsInline = true };
                    env["SystemRoot"] = inputs.SystemRoot;
                    table["env"] = env;
                }
                table["startup_timeout_sec"] = new TomlInteger { Value = 300 };
            }
            return table;
        }

        internal static bool SameToml(TomlNode left, TomlNode right)
        {
            if (left is TomlTable table && right is TomlTable other)
            {
                var keys = table.Keys.ToArray();
                var otherKeys = other.Keys.ToArray();
                return keys.OrderBy(key => key).SequenceEqual(otherKeys.OrderBy(key => key)) && keys.All(key => SameToml(table[key], other[key]));
            }
            if (left is TomlArray array && right is TomlArray otherArray)
                return array.ChildrenCount == otherArray.ChildrenCount
                    && Enumerable.Range(0, array.ChildrenCount).All(index => SameToml(array[index], otherArray[index]));
            return left.GetType() == right.GetType() && left.ToInlineToml() == right.ToInlineToml();
        }

        private static List<string> TomlKeyPath(string statement, bool header)
        {
            var parsed = TryParseToml(statement) ?? throw new FormatException("Codex TOML entry could not be located safely; configuration was not changed.");
            var path = new List<string>();
            TomlNode node = parsed;
            while (node is TomlTable table && table.Keys.Count() == 1)
            {
                string key = table.Keys.Single();
                path.Add(key);
                node = table[key];
                if (header && node is TomlArray array && array.IsTableArray && array.ChildrenCount == 1)
                    node = array[0];
            }
            return path;
        }

        private static int KeySeparator(string statement)
        {
            char quote = '\0';
            for (int i = 0; i < statement.Length; i++)
            {
                char c = statement[i];
                if (quote == '"' && c == '\\')
                    i++;
                else if (quote != '\0' && c == quote)
                    quote = '\0';
                else if (quote == '\0' && (c == '"' || c == '\''))
                    quote = c;
                else if (quote == '\0' && c == '=')
                    return i;
            }
            throw new FormatException("Codex TOML key could not be located safely; configuration was not changed.");
        }

        private static IEnumerable<(int start, int length)> TomlStatements(string document)
        {
            int start = 0,
                depth = 0;
            char quote = '\0';
            bool multiline = false,
                comment = false;
            for (int i = 0; i < document.Length; i++)
            {
                char c = document[i];
                if (comment)
                {
                    if (c != '\n')
                        continue;
                    comment = false;
                }
                else if (quote != '\0')
                {
                    if (quote == '"' && c == '\\')
                    {
                        i++;
                        continue;
                    }
                    if (c != quote)
                        continue;
                    if (!multiline)
                        quote = '\0';
                    else if (i + 2 < document.Length && document[i + 1] == quote && document[i + 2] == quote)
                    {
                        i += 2;
                        // Tommy accepts up to two content quotes next to a closing triple.
                        // Consume the full run so a fourth quote cannot open another string
                        // and absorb a following standalone comment into this statement.
                        for (int extra = 0; extra < 2 && i + 1 < document.Length && document[i + 1] == quote; extra++)
                            i++;
                        quote = '\0';
                        multiline = false;
                    }
                    continue;
                }
                else if (c == '#')
                    comment = true;
                else if (c == '"' || c == '\'')
                {
                    quote = c;
                    multiline = i + 2 < document.Length && document[i + 1] == c && document[i + 2] == c;
                    if (multiline)
                        i += 2;
                }
                else if (c == '[' || c == '{')
                    depth++;
                else if (c == ']' || c == '}')
                    depth--;
                if (c == '\n' && depth == 0 && quote == '\0')
                {
                    yield return (start, i + 1 - start);
                    start = i + 1;
                }
            }
            if (start < document.Length)
                yield return (start, document.Length - start);
        }

        public static bool TryParseCodexServer(string toml, out string command, out string[] args, out string url)
        {
            command = null;
            args = null;
            url = null;

            var root = TryParseToml(toml);
            if (root == null)
                return false;

            if (!TryGetTable(root, "mcp_servers", out var servers) && !TryGetTable(root, "mcpServers", out servers))
            {
                return false;
            }

            if (!TryGetTable(servers, "unityMCP", out var unity))
            {
                return false;
            }

            // Check for HTTP mode (url field)
            url = GetTomlString(unity, "url");
            if (!string.IsNullOrEmpty(url))
            {
                // HTTP mode detected - return true with url
                return true;
            }

            // Check for stdio mode (command + args)
            command = GetTomlString(unity, "command");
            args = GetTomlStringArray(unity, "args");

            return !string.IsNullOrEmpty(command) && args != null;
        }

        /// <summary>
        /// Safely parses TOML string, returning null on failure
        /// </summary>
        private static TomlTable TryParseToml(string toml)
        {
            if (string.IsNullOrWhiteSpace(toml))
                return null;

            try
            {
                using var reader = new StringReader(toml);
                return TOML.Parse(reader);
            }
            catch (TomlParseException)
            {
                return null;
            }
            catch (TomlSyntaxException)
            {
                return null;
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>
        /// Creates a TomlTable for the unityMCP server configuration
        /// </summary>
        /// <param name="uvPath">Path to uv executable (used as fallback if uvx is not available)</param>
        private static TomlTable CreateUnityMcpTable(string uvPath)
        {
            var unityMCP = new TomlTable();

            // Check transport preference
            bool useHttpTransport = EditorConfigurationCache.Instance.UseHttpTransport;

            if (useHttpTransport)
            {
                // HTTP mode: Use url field
                string httpUrl = HttpEndpointUtility.GetMcpRpcUrl();
                unityMCP["url"] = new TomlString { Value = httpUrl };
                AddHttpAuthHeaders(unityMCP);
            }
            else
            {
                // Stdio mode: Use command and args
                var (uvxPath, _, packageName) = AssetPathUtility.GetUvxCommandParts();

                unityMCP["command"] = new TomlString { Value = uvxPath };

                var argsArray = new TomlArray();
                foreach (var arg in ConfigJsonBuilder.BuildUvxArgs(uvxPath, null, packageName))
                {
                    argsArray.Add(new TomlString { Value = arg });
                }
                unityMCP["args"] = argsArray;

                // Add Windows-specific environment configuration for stdio mode
                var platformService = MCPServiceLocator.Platform;
                if (platformService.IsWindows())
                {
                    var envTable = new TomlTable { IsInline = true };
                    envTable["SystemRoot"] = new TomlString { Value = platformService.GetSystemRoot() };
                    unityMCP["env"] = envTable;
                }

                // Allow extra time for uvx to download packages on first run
                unityMCP["startup_timeout_sec"] = new TomlInteger { Value = 300 };
            }

            return unityMCP;
        }

        private static void AddHttpAuthHeaders(TomlTable server)
        {
            if (!HttpEndpointUtility.IsRemoteScope())
            {
                if (!CodexHttpAuth.SupportsHeadersHelper())
                {
                    throw new InvalidOperationException(CodexHttpAuth.UnsupportedMessage);
                }
                server["http_headers_helper"] = new TomlString { Value = LocalHttpAuth.CommandForEndpoint(GetTomlString(server, "url")) };
                return;
            }
            var headers = HttpEndpointUtility.GetAuthHeaders();
            if (headers.Count == 0)
            {
                return;
            }
            var table = new TomlTable { IsInline = true };
            foreach (var header in headers)
            {
                table[header.Key] = new TomlString { Value = header.Value };
            }
            server["http_headers"] = table;
        }

        internal static bool TryValidateServerEnabled(string toml, out string reason)
        {
            reason = "Invalid Codex server configuration. Click Configure to update.";
            var root = TryParseToml(toml);
            if (
                root == null
                || (!TryGetTable(root, "mcp_servers", out var servers) && !TryGetTable(root, "mcpServers", out servers))
                || !TryGetTable(servers, "unityMCP", out var server)
            )
                return false;
            return TryValidateServerEnabled(server, out reason);
        }

        private static bool TryValidateServerEnabled(TomlTable server, out string reason)
        {
            reason = null;
            if (server.TryGetNode("enabled", out var enabled) && (enabled is not TomlBoolean flag || !flag.Value))
            {
                reason = "Codex unityMCP is disabled or has an invalid enabled setting. Enable it in the config file.";
                return false;
            }
            return true;
        }

        internal static bool TryValidateHttpServer(string toml, IDictionary<string, string> expectedHeaders, out string reason)
        {
            reason = "Invalid Codex HTTP configuration. Click Configure to update.";
            var root = TryParseToml(toml);
            if (
                root == null
                || !root.TryGetNode("mcp_servers", out var serversNode)
                || serversNode is not TomlTable servers
                || !servers.TryGetNode("unityMCP", out var serverNode)
                || serverNode is not TomlTable server
            )
            {
                return false;
            }

            if (!TryValidateServerEnabled(server, out var activationReason))
            {
                reason = activationReason;
                return false;
            }
            foreach (var key in new[] { "command", "args", "env", "env_vars", "cwd", "bearer_token" })
            {
                if (server.TryGetNode(key, out _))
                {
                    return false;
                }
            }

            bool hasHelper = server.TryGetNode("http_headers_helper", out _);
            bool managedHelper = IsManagedHttpHelper(server, acceptHistorical: false);
            if (hasHelper && !managedHelper && IsManagedHttpHelper(server))
            {
                reason = "Click Configure to upgrade the generated Codex authentication helper.";
                return false;
            }
            if ((hasHelper && !managedHelper) || (TryGetTable(server, "env_http_headers", out var envHeaders) && envHeaders.Keys.Any(IsManagedAuthHeader)))
            {
                reason = "Custom Codex HTTP authentication requires manual validation in Codex; it has not been changed.";
                return false;
            }
            if (server.TryGetNode("env_http_headers", out var envNode) && envNode is not TomlTable)
            {
                return false;
            }

            TomlTable headers = null;
            if (server.TryGetNode("http_headers", out var headersNode))
            {
                if (headersNode is not TomlTable table)
                {
                    return false;
                }
                headers = table;
            }
            if (managedHelper)
            {
                if (headers != null && headers.Keys.Any(IsManagedAuthHeader))
                {
                    return false;
                }
                reason = CodexHttpAuth.SupportsHeadersHelper() ? null : CodexHttpAuth.UnsupportedMessage;
                return reason == null;
            }
            if (expectedHeaders == null)
            {
                expectedHeaders = HttpEndpointUtility.GetAuthHeaders();
                if (!HttpEndpointUtility.IsRemoteScope())
                {
                    reason = "Codex uses a static local token. Click Configure for automatic token lookup, or select stdio for an older Codex.";
                    return false;
                }
            }
            reason = "Codex HTTP authentication is missing or outdated. Click Configure, then restart Codex.";
            foreach (var expected in expectedHeaders)
            {
                var keys = headers?.Keys.Where(key => string.Equals(key, expected.Key, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (
                    keys == null
                    || keys.Length != 1
                    || headers[keys[0]] is not TomlString value
                    || !string.Equals(value.Value, expected.Value, StringComparison.Ordinal)
                )
                {
                    return false;
                }
            }
            if (
                headers != null
                && headers
                    .Keys.Where(IsManagedAuthHeader)
                    .Any(key => !expectedHeaders.Keys.Any(expected => string.Equals(key, expected, StringComparison.OrdinalIgnoreCase)))
            )
            {
                return false;
            }

            reason = null;
            return true;
        }

        private static bool IsManagedHttpHelper(TomlTable server, bool acceptHistorical = true)
        {
            string helper = GetTomlString(server, "http_headers_helper");
            if (string.IsNullOrEmpty(helper))
            {
                return false;
            }
            try
            {
                string url = GetTomlString(server, "url");
                return helper == LocalHttpAuth.CommandForEndpoint(url)
                    || acceptHistorical && helper == LocalHttpAuth.CommandForEndpoint(url, historicalWindowsQuoting: true);
            }
            catch (ArgumentException)
            {
                return false;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private static void ValidateOptionalTable(TomlTable parent, string key, string path)
        {
            if (parent.TryGetNode(key, out var node) && node is not TomlTable)
                throw new FormatException($"Existing Codex configuration '{path}' must be a TOML table.");
        }

        private static bool IsManagedAuthHeader(string key) => ConfigJsonBuilder.IsManagedAuthHeader(key);

        private static FormatException IncompatibleTransportSetting(string key, bool useHttpTransport)
        {
            string transport = useHttpTransport ? "HTTP" : "stdio";
            return new FormatException(
                $"Existing Codex setting 'mcp_servers.unityMCP.{key}' is incompatible with {transport}. "
                    + "Remove or migrate this setting manually before changing transport."
            );
        }

        private static TomlTable GetOrCreateTable(TomlTable parent, string key, string path)
        {
            ValidateOptionalTable(parent, key, path);
            if (parent.TryGetNode(key, out var node))
                return (TomlTable)node;
            var table = new TomlTable();
            parent[key] = table;
            return table;
        }

        private static bool TryGetTable(TomlTable parent, string key, out TomlTable table)
        {
            table = null;
            if (parent == null)
                return false;

            if (parent.TryGetNode(key, out var node))
            {
                if (node is TomlTable tbl)
                {
                    table = tbl;
                    return true;
                }

                if (node is TomlArray array)
                {
                    var firstTable = array.Children.OfType<TomlTable>().FirstOrDefault();
                    if (firstTable != null)
                    {
                        table = firstTable;
                        return true;
                    }
                }
            }

            return false;
        }

        private static string GetTomlString(TomlTable table, string key)
        {
            if (table != null && table.TryGetNode(key, out var node))
            {
                if (node is TomlString str)
                    return str.Value;
                if (node.HasValue)
                    return node.ToString();
            }
            return null;
        }

        private static string[] GetTomlStringArray(TomlTable table, string key)
        {
            if (table == null)
                return null;
            if (!table.TryGetNode(key, out var node))
                return null;

            if (node is TomlArray array)
            {
                List<string> values = new List<string>();
                foreach (TomlNode element in array.Children)
                {
                    if (element is TomlString str)
                    {
                        values.Add(str.Value);
                    }
                    else if (element.HasValue)
                    {
                        values.Add(element.ToString());
                    }
                }

                return values.Count > 0 ? values.ToArray() : Array.Empty<string>();
            }

            if (node is TomlString single)
            {
                return new[] { single.Value };
            }

            return null;
        }
    }
}
