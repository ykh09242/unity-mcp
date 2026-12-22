using System;
using System.Threading.Tasks;
using MCPForUnity.Editor.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace MCPForUnity.Editor.Services.Transport
{
    /// <summary>A response envelope retained as structured data until the transport writes it.</summary>
    internal sealed class TransportCommandResponse
    {
        private TransportCommandResponse(object payload) => this.payload = payload;

        private object payload;
        private JObject admission;
        private JObject resume;
        internal JToken BusinessPayload => payload as JToken;
        public object Payload => Wrap(payload);

        private object Wrap(object business)
        {
            object inner = admission == null ? business : new { native_arbitration = admission, payload = business };
            return resume == null ? inner : new { command_resume = resume, payload = inner };
        }

        internal TransportCommandResponse WithResume(JObject receipt)
        {
            resume = receipt;
            return this;
        }

        // Only the dispatcher attaches provenance, after checking the transport-owned request binding.
        internal TransportCommandResponse WithAdmission(JObject request, bool notStarted = false, NativeAdmissionBlocker blocker = default)
        {
            if (!IsBoundRequest(request))
                return this;
            admission = new JObject
            {
                ["version"] = 1,
                ["request_nonce"] = request.Value<string>("request_nonce"),
                ["instance_generation"] = NativeCommandArbitrator.Shared.Generation,
                ["disposition"] = notStarted ? "not_started" : "started",
                ["retryable"] = notStarted && blocker.Retryable,
            };
            if (notStarted)
            {
                admission["reason"] = blocker.Reason;
                // Keep the negotiated proof schema unchanged for older servers.
                // Diagnostics belong to the refusal payload, not replay authority.
                if (blocker.RecoveryAction != null && payload is JObject result)
                {
                    var data = result["data"] as JObject;
                    if (data == null)
                        result["data"] = data = new JObject();
                    var coordination = new JObject
                    {
                        ["blocked"] = true,
                        ["reason"] = blocker.Reason,
                        ["retryable"] = blocker.Retryable,
                        ["recovery_action"] = blocker.RecoveryAction,
                    };
                    if (blocker.Recovery != null)
                        coordination["recovery"] = JObject.FromObject(blocker.Recovery);
                    data["native_coordination"] = coordination;
                }
            }
            return this;
        }

        internal static bool IsBoundRequest(JObject request) =>
            request?["version"]?.Type == JTokenType.Integer
            && request["version"].ToString(Formatting.None) == "1"
            && request["request_nonce"]?.Type == JTokenType.String
            && request.Value<string>("request_nonce").Length >= 16
            && request.Value<string>("request_nonce").Length <= 128
            && request["instance_generation"]?.Type == JTokenType.String
            && request.Value<string>("instance_generation") == NativeCommandArbitrator.Shared.Generation;

        public string ToJson() => Serialize(null);

        internal static string ToWebSocketJson(string id, object result) =>
            (result as TransportCommandResponse ?? new TransportCommandResponse(result)).Serialize(id);

        private string Serialize(string id)
        {
            object Wire(object business)
            {
                var result = Wrap(business);
                return id == null
                    ? result
                    : new
                    {
                        type = "command_result",
                        id,
                        result,
                    };
            }
            try
            {
                return BoundedResponseJson.Serialize(Wire(payload));
            }
            catch (InvalidResponseJsonException)
            {
                return BoundedResponseJson.Serialize(Wire(InvalidPayload()));
            }
            catch (ResponseLimitException)
            {
                // Only replace the business result. These proofs were established by the
                // transport, and cannot be reconstructed from a handler's JSON.
                return BoundedResponseJson.Serialize(Wire(LimitPayload()));
            }
        }

        private static JObject BoundResumeReceipt(JObject request, string state)
        {
            string invocation = request?["invocation_id"]?.Type == JTokenType.String ? (string)request["invocation_id"] : null;
            return
                CommandResumeJournal.IsIdentity(invocation)
                && request?["version"]?.Type == JTokenType.Integer
                && request["version"].ToString(Formatting.None) == "1"
                && request["editor_session_id"]?.Type == JTokenType.String
                && (string)request["editor_session_id"] == CommandResumeState.SessionId
                ? new JObject
                {
                    ["version"] = 1,
                    ["invocation_id"] = invocation,
                    ["editor_session_id"] = CommandResumeState.SessionId,
                    ["state"] = state,
                }
                : null;
        }

        internal static TransportCommandResponse QueueCapacity(JObject arbitration, JObject resume)
        {
            const string reason = "command_queue_capacity";
            bool fresh = resume == null || resume["action"]?.Type == JTokenType.String && (string)resume["action"] == "new";
            var receipt = BoundResumeReceipt(resume, fresh ? "unavailable" : "unknown");
            var error = new JObject { ["status"] = "error", ["error"] = "Command queue capacity reached" };
            if (IsBoundRequest(arbitration) || receipt != null)
            {
                error["success"] = false;
                error["code"] = reason;
                if (fresh)
                    error["data"] = new JObject
                    {
                        ["reason"] = reason,
                        ["execution"] = "not_started",
                        ["dispatch"] = "not_dispatched",
                    };
            }
            // Arbitration describes this frame. The journal was not consulted for an
            // earlier invocation, so a continuation must preserve its original uncertainty.
            return new TransportCommandResponse(error).WithAdmission(arbitration, true, new NativeAdmissionBlocker(reason, false)).WithResume(receipt);
        }

        internal static TransportCommandResponse Interrupted(Command command, string detail, bool mayHaveStarted)
        {
            var bound = IsBoundRequest(command?.arbitration);
            var receipt = BoundResumeReceipt(command?.resume, "unknown");
            bool resumeBound = receipt != null;
            // An earlier attempt of a resumable invocation may have run even if this
            // transport did not dispatch. Never certify its completion or permit replay.
            bool unknown = mayHaveStarted || resumeBound;
            if (detail?.Length > 512)
                detail = detail.Substring(0, 512);
            if (unknown && (bound || resumeBound))
                detail += ". The command outcome is unknown. Inspect the target state before retrying.";
            var error = new JObject { ["status"] = "error", ["error"] = detail };
            if (unknown && bound && !resumeBound)
            {
                // An ordinary business failure passes through both legacy result adapters.
                error = new JObject
                {
                    ["status"] = "success",
                    ["result"] = new JObject
                    {
                        ["success"] = false,
                        ["error"] = detail,
                        ["hint"] = "inspect_state_before_retry",
                        ["data"] = new JObject { ["reason"] = "outcome_unknown" },
                    },
                };
            }
            var response = new TransportCommandResponse(error).WithAdmission(
                command?.arbitration,
                !unknown,
                new NativeAdmissionBlocker("command_interrupted", false)
            );
            return response.WithResume(receipt);
        }

        internal static JObject InvalidPayload() =>
            new JObject
            {
                ["status"] = "error",
                ["code"] = "invalid_response_payload",
                ["error"] = "Invalid response payload. Inspect the target state before repeating the command.",
            };

        internal static JObject LimitPayload() =>
            new JObject
            {
                ["status"] = "error",
                ["code"] = "result_payload_limit",
                ["error"] = "Command result exceeds the transport size or complexity limit. Inspect the target state before repeating the command.",
            };

        // Freeze Unity-facing values on the dispatcher thread without an intermediate JSON string.
        public static TransportCommandResponse FromObject(object payload)
        {
            try
            {
                return new TransportCommandResponse(BoundedResponseJson.Freeze(payload));
            }
            catch (InvalidResponseJsonException)
            {
                return new TransportCommandResponse(InvalidPayload());
            }
            catch (ResponseLimitException)
            {
                return new TransportCommandResponse(LimitPayload());
            }
        }

        // Compatibility path for serializers that require the original text writer.
        public static TransportCommandResponse FromJson(string json)
        {
            try
            {
                return new TransportCommandResponse(BoundedResponseJson.Parse(json));
            }
            catch (ResponseLimitException)
            {
                return FromObject(LimitPayload());
            }
            catch (Exception error) when (error is JsonException || error is ArgumentNullException)
            {
                return new TransportCommandResponse(InvalidPayload());
            }
        }
    }

    internal sealed class TransportCommandOperation
    {
        public TransportCommandOperation(Task<TransportCommandResponse> response, Task completion, Task<string> jsonResponse)
        {
            Response = response;
            Completion = completion;
            JsonResponse = jsonResponse;
        }

        public Task<TransportCommandResponse> Response { get; }

        // A deadline can cancel the response while an existing Unity handler is still changing state.
        public Task Completion { get; }
        public Task<string> JsonResponse { get; }
    }
}
