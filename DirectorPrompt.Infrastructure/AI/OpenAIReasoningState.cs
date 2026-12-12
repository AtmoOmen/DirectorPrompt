using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using OpenAI.Chat;

namespace DirectorPrompt.Infrastructure.AI;

internal sealed class OpenAIReasoningState
{
    private const string DUMMY_THOUGHT_SIGNATURE = "skip_thought_signature_validator";

    private readonly Dictionary<int, string> toolCallIDs = [];

    public JsonObject Reasoning { get; init; } = [];

    public Dictionary<int, JsonObject> ToolExtras { get; init; } = [];

    public Dictionary<string, JsonObject> ToolExtrasByID { get; init; } = [];

    public bool HasData =>
        Reasoning.Count      > 0 ||
        ToolExtras.Count     > 0 ||
        ToolExtrasByID.Count > 0;

    public string Append(JsonElement response, bool streaming)
    {
        if (!response.TryGetProperty("choices", out var choices) ||
            choices.GetArrayLength() == 0                        ||
            !choices[0].TryGetProperty
            (
                streaming ?
                    "delta" :
                    "message",
                out var message
            ))
            return string.Empty;

        var text = string.Empty;

        foreach (var name in new[] { "reasoning_content", "reasoning", "thinking", "reasoning_details" })
        {
            if (!message.TryGetProperty(name, out var value) || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                continue;

            Merge(Reasoning, name, JsonNode.Parse(value.GetRawText()));

            if (text.Length == 0)
                text = ReadText(value);
        }

        if (message.TryGetProperty("tool_calls", out var calls))
        {
            var ordinal = 0;

            foreach (var call in calls.EnumerateArray())
            {
                var hasIndex = call.TryGetProperty("index", out var callIndex) &&
                               callIndex.ValueKind == JsonValueKind.Number;
                var index = hasIndex ?
                                callIndex.GetInt32() :
                                ordinal;
                ordinal++;

                var callID = call.TryGetProperty("id", out var idElement) &&
                             idElement.ValueKind == JsonValueKind.String ?
                                 idElement.GetString() :
                                 null;

                if (!string.IsNullOrEmpty(callID))
                    toolCallIDs[index] = callID;
                else if (hasIndex && toolCallIDs.TryGetValue(index, out var mappedID))
                    callID = mappedID;

                if (!call.TryGetProperty("extra_content", out var extra) ||
                    extra.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
                    continue;

                var extraNode = JsonNode.Parse(extra.GetRawText());

                if (!string.IsNullOrEmpty(callID))
                {
                    if (!ToolExtrasByID.TryGetValue(callID, out var storedByID))
                    {
                        storedByID = [];
                        ToolExtrasByID.Add(callID, storedByID);
                    }

                    Merge(storedByID, "extra_content", extraNode?.DeepClone());
                }

                if (hasIndex || string.IsNullOrEmpty(callID))
                {
                    if (!ToolExtras.TryGetValue(index, out var stored))
                    {
                        stored = [];
                        ToolExtras.Add(index, stored);
                    }

                    Merge(stored, "extra_content", extraNode);
                }
            }
        }

        return text;
    }

    public void Attach(IList<AIContent> contents)
    {
        if (contents.Count == 0)
            return;

        if (!HasData && !contents.OfType<FunctionCallContent>().Any())
            return;

        foreach (var content in contents)
        {
            content.AdditionalProperties                               ??= [];
            content.AdditionalProperties[nameof(OpenAIReasoningState)] =   this;
        }
    }

    public void Apply(AssistantChatMessage message, bool requiresThoughtSignature)
    {
#pragma warning disable SCME0001
        foreach (var (name, value) in Reasoning)
            message.Patch.Set(Encoding.UTF8.GetBytes("$." + name), BinaryData.FromString(value!.ToJsonString()));

        var         hasThoughtSignature = false;
        JsonObject? firstToolExtra      = null;

        for (var index = 0; index < message.ToolCalls.Count; index++)
        {
            var call = message.ToolCalls[index];

            if (!TryGetToolExtra(call.Id, index, out var stored) ||
                stored["extra_content"] is not { } extraContent)
                continue;

            if (index == 0 && extraContent is JsonObject firstObject)
                firstToolExtra = firstObject.DeepClone().AsObject();

            if (HasThoughtSignature(extraContent))
                hasThoughtSignature = true;

            call.Patch.Set("$.extra_content"u8, BinaryData.FromString(extraContent.ToJsonString()));
        }

        if (requiresThoughtSignature && message.ToolCalls.Count > 0 && !hasThoughtSignature)
        {
            var extra  = firstToolExtra                ?? new JsonObject();
            var google = extra["google"] as JsonObject ?? new JsonObject();
            google["thought_signature"] = DUMMY_THOUGHT_SIGNATURE;
            extra["google"]             = google.DeepClone();
            message.ToolCalls[0].Patch.Set("$.extra_content"u8, BinaryData.FromString(extra.ToJsonString()));
        }
#pragma warning restore SCME0001
    }

    private bool TryGetToolExtra(string? callID, int index, out JsonObject extra)
    {
        if (!string.IsNullOrEmpty(callID) && ToolExtrasByID.TryGetValue(callID, out extra!))
            return true;

        return ToolExtras.TryGetValue(index, out extra!);
    }

    private static bool HasThoughtSignature(JsonNode extraContent) =>
        extraContent["google"]?["thought_signature"] is JsonValue value &&
        value.TryGetValue<string>(out var signature)                    &&
        !string.IsNullOrEmpty(signature);

    private static string ReadText(JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString() ?? string.Empty;
            case JsonValueKind.Array:
                return string.Concat(value.EnumerateArray().Select(ReadText));
            case JsonValueKind.Object:
                break;
            default:
                return string.Empty;
        }

        if (value.TryGetProperty("type", out var type) && type.GetString() is "reasoning.encrypted" or "redacted_thinking")
            return string.Empty;

        foreach (var name in new[] { "text", "summary", "thinking" })
        {
            if (value.TryGetProperty(name, out var text))
                return ReadText(text);
        }

        return string.Empty;
    }

    private static void Merge(JsonObject target, string name, JsonNode? value)
    {
        switch (target[name], value)
        {
            case (JsonObject existingObject, JsonObject incomingObject):
            {
                foreach (var (key, child) in incomingObject)
                    Merge(existingObject, key, child?.DeepClone());

                break;
            }
            case (JsonArray existingArray, JsonArray incomingArray):
            {
                foreach (var item in incomingArray)
                {
                    var index = item is JsonObject indexed ?
                                    indexed["index"]?.GetValue<int>() :
                                    null;
                    var existing = index is null ?
                                       null :
                                       existingArray.OfType<JsonObject>().FirstOrDefault(entry => entry["index"]?.GetValue<int>() == index);

                    if (existing is not null && item is JsonObject incoming)
                    {
                        foreach (var (key, child) in incoming)
                            Merge(existing, key, child?.DeepClone());
                    }
                    else
                    {
                        existingArray.Add(item?.DeepClone());
                    }
                }

                break;
            }
            case (JsonValue existingValue, JsonValue incomingValue) when
                existingValue.TryGetValue<string>
                    (out var previous)                          &&
                incomingValue.TryGetValue<string>(out var next) &&
                name is "reasoning_content" or "reasoning" or "thinking" or "text" or "summary" or "data" or "signature":
                target[name] = previous + next;
                break;
            default:
                target[name] = value;
                break;
        }
    }
}
