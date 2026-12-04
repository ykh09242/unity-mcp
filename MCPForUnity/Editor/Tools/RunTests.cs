using System;
using System.Threading.Tasks;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Resources.Tests;
using MCPForUnity.Editor.Services;
using Newtonsoft.Json.Linq;
using UnityEditor.TestTools.TestRunner.Api;

namespace MCPForUnity.Editor.Tools
{
    /// <summary>
    /// Starts a Unity Test Runner run asynchronously and returns a job id immediately.
    /// Use get_test_job(job_id) to poll status/results.
    /// </summary>
    [McpForUnityTool("run_tests", AutoRegister = false, Group = "testing")]
    public static class RunTests
    {
        public static Task<object> HandleCommand(JObject @params)
        {
            var admission = TestJobAdmission.NotCreated;
            Task<object> StartError(string message, JObject data = null)
            {
                if (admission != TestJobAdmission.Unknown)
                {
                    data ??= new JObject();
                    data["test_job_created"] = false;
                }
                return Task.FromResult<object>(new ErrorResponse(message, data));
            }
            try
            {
                // Check for clear_stuck action first
                if (ParamCoercion.CoerceBool(@params?["clear_stuck"], false))
                {
                    admission = TestJobAdmission.Unknown; // This separate action operates on an existing job.
                    bool wasCleared = TestJobManager.ClearStuckJob();
                    return Task.FromResult<object>(
                        new SuccessResponse(wasCleared ? "Stuck job cleared." : "No running job to clear.", new { cleared = wasCleared })
                    );
                }

                // An older Editor rejects this structured mode before it can ignore
                // a requested preservation policy and start a legacy run.
                var options = @params?["mode"] as JObject;
                if (
                    @params?["scene_save_policy"] != null
                    || @params?["sceneSavePolicy"] != null
                    || @params?["case_id"] != null
                    || @params?["caseId"] != null
                    || @params?["snapshot"] != null
                )
                    return StartError("Native test options must be fields of mode with its name, or use the run_tests tool.");
                string modeStr = options == null ? @params?["mode"]?.ToString() : (string)options["name"];
                if (options == null && string.IsNullOrWhiteSpace(modeStr))
                {
                    modeStr = "EditMode";
                }

                if (!ModeParser.TryParse(modeStr, out var parsedMode, out var parseError))
                {
                    return StartError(parseError);
                }

                long runTimeoutMs = 0;
                if (@params?["runTimeoutMs"] != null)
                {
                    if (
                        @params["runTimeoutMs"].Type != JTokenType.Integer
                        || !long.TryParse(@params["runTimeoutMs"].ToString(), out runTimeoutMs)
                        || runTimeoutMs < 1
                        || runTimeoutMs > TestJobManager.MaxRunTimeoutMs
                    )
                        return StartError("runTimeoutMs must be 1..86400000 milliseconds.");
                    if (!NativeTestRunControl.Available)
                        return StartError("unsupported_native_test_control");
                }
                var p = new ToolParams(@params);
                bool includeDetails = p.GetBool("includeDetails");
                bool includeFailedTests = p.GetBool("includeFailedTests");

                var filterOptions = GetFilterOptions(p);
                if (options != null)
                {
                    int expectedFields = 1;
                    if (options.ContainsKey("job_id") || options.ContainsKey("job_session"))
                    {
                        if (options["job_id"]?.Type != JTokenType.String || options["job_session"]?.Type != JTokenType.String)
                            return StartError("An owned test start requires job_id and job_session.");
                        expectedFields += 2;
                    }
                    if (options.ContainsKey("scene_save_policy"))
                    {
                        var policy = (string)options["scene_save_policy"];
                        if (policy != "save" && policy != "preserve")
                            return StartError("scene_save_policy must be save or preserve.");
                        filterOptions.SceneSavePolicy = policy;
                        expectedFields++;
                    }
                    if (options.ContainsKey("case_id") || options.ContainsKey("snapshot"))
                    {
                        if (
                            options["case_id"]?.Type != JTokenType.String
                            || string.IsNullOrWhiteSpace((string)options["case_id"])
                            || options["snapshot"]?.Type != JTokenType.String
                            || !Guid.TryParseExact((string)options["snapshot"], "N", out _)
                        )
                            return StartError("Supply case_id and its discovery snapshot from mcpforunity://tests.");
                        if (
                            filterOptions.TestNames != null
                            || filterOptions.GroupNames != null
                            || filterOptions.CategoryNames != null
                            || filterOptions.AssemblyNames != null
                        )
                            return StartError("case_id cannot be combined with other test selectors.");
                        if (MCPServiceLocator.Tests is not TestRunnerService runner)
                            return StartError("test_case_selection_unavailable");
                        filterOptions.CaseId = (string)options["case_id"];
                        filterOptions.DiscoverySnapshot = (string)options["snapshot"];
                        if (options["job_id"] == null || TestJobManager.GetJob((string)options["job_id"]) == null)
                            runner.ResolveCase(parsedMode.Value, filterOptions);
                        expectedFields += 2;
                    }
                    if (options.Count != expectedFields || expectedFields == 1)
                        return StartError("Unsupported test admission options.");
                }
                // Upgraded native peers always guard newly started public runs. Internal
                // runner callers retain their existing service contract.
                filterOptions.RequireSourceFreshness = true;
                filterOptions.SourceToken = (string)@params?["source_token"];
                if (filterOptions.SourceToken == null || !System.Text.RegularExpressions.Regex.IsMatch(filterOptions.SourceToken, "\\A[a-f0-9]{64}\\z"))
                    return StartError("source_freshness_required", new JObject { ["reason"] = "source_token_required" });
                long initTimeoutMs = p.GetInt("initTimeout") ?? 0;
                string jobId = TestJobManager.StartJob(
                    out admission,
                    parsedMode.Value,
                    filterOptions,
                    initTimeoutMs,
                    runTimeoutMs,
                    (string)@params?["console_window_id"],
                    (string)options?["job_id"],
                    (string)options?["job_session"]
                );

                return Task.FromResult<object>(
                    new SuccessResponse(
                        "Test job started.",
                        new
                        {
                            job_id = jobId,
                            status = TestJobManager.GetJob(jobId)?.Status.ToString().ToLowerInvariant() ?? "running",
                            mode = parsedMode.Value.ToString(),
                            include_details = includeDetails,
                            include_failed_tests = includeFailedTests,
                            source_token = filterOptions.SourceToken,
                            source_freshness_required = true,
                            scene_save_policy = filterOptions.SceneSavePolicy ?? "legacy",
                        }
                    )
                );
            }
            catch (TestCaseSelectionException ex)
            {
                return StartError(ex.Code, new JObject { ["hint"] = ex.Message });
            }
            catch (Exception ex)
            {
                if (admission == TestJobAdmission.Busy)
                {
                    return StartError("tests_running", new JObject { ["reason"] = "tests_running", ["retry_after_ms"] = 5000 });
                }
                return StartError($"Failed to start test job: {ex.Message}");
            }
        }

        private static TestFilterOptions GetFilterOptions(ToolParams parameters)
        {
            string[] ReadSelector(string key)
            {
                var values = parameters.GetStringArray(key, strict: true);
                if (values == null && parameters.GetRaw(key) is JToken supplied && supplied.Type != JTokenType.Null)
                    throw new ArgumentException($"'{key}' must contain at least one non-blank name.", key);
                return values;
            }

            return new TestFilterOptions
            {
                TestNames = ReadSelector("testNames"),
                GroupNames = ReadSelector("groupNames"),
                CategoryNames = ReadSelector("categoryNames"),
                AssemblyNames = ReadSelector("assemblyNames"),
            };
        }
    }
}
