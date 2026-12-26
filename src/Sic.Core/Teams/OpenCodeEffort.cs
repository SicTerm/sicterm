using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sic.Core.Teams;

/// <summary>OpenCode 2 selects the session model before the agent preference. Keep their variants in step.</summary>
internal sealed record OpenCodeEffort(string? Config, string? Argument, string? Variant, bool Overridden, bool Available,
    bool Invalid = false, string? Model = null)
{
    internal static OpenCodeEffort For(string? model, string? agent, string? request, string? existing)
    {
        // JsonNode can defer errors until properties are read. Keep the entire merge inside the fallback.
        try
        {
            var root = existing is null ? new JsonObject()
                : JsonNode.Parse(existing, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false }) as JsonObject;
            if (root is not null) return Merge(root, model, agent, request, existing);
        }
        catch (Exception) { /* Leave unreadable inherited content for OpenCode itself. */ }
        return new(existing, null, null, false, false, Invalid: true);
    }

    private static OpenCodeEffort Merge(JsonObject root, string? model, string? agent, string? request, string? existing)
    {
        // Only a lead gets SicTerm's MCP server. Keep unrelated user settings and servers in this layer.
        var servers = (root["mcp"] as JsonObject)?["servers"] as JsonObject;
        var cleaned = servers?.Remove(TeamLaunch.ServerName) == true ? root.ToJsonString() : existing;
        agent ??= Text(root["defaultAgent"]) ?? Text(root["default_agent"]) ?? "build";
        var agents = root["agents"] as JsonObject;
        var selected = agents?[agent] as JsonObject;
        var configured = selected?["model"] ?? root["model"];
        var reference = model ?? Text(configured);
        string? provider, id, variant;
        if (reference is not null)
        {
            var parts = reference.Split('#', 2);
            variant = parts.ElementAtOrDefault(1);
            var pair = parts[0].Split('/', 2);
            provider = pair[0];
            id = pair.ElementAtOrDefault(1);
        }
        else
        {
            var value = configured as JsonObject;
            provider = Text(value?["providerID"]);
            id = Text(value?["model"]);
            variant = Text(value?["variant"]);
        }
        if (request is null) return new(cleaned, null, variant, false, false, Model: reference ?? (provider is null || id is null ? null : $"{provider}/{id}"));
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(agent))
            return new(cleaned, null, variant, false, false);

        if (agents is null) root["agents"] = agents = new JsonObject();
        if (selected is null) agents[agent] = selected = new JsonObject();
        var hadVariant = selected["model"] is JsonObject prior ? prior["variant"] is not null : Text(selected["model"])?.Contains('#') == true;
        selected["model"] = new JsonObject { ["providerID"] = provider, ["model"] = id, ["variant"] = request };
        var chosen = $"{provider}/{id}#{request}";
        return new(root.ToJsonString(), model is null ? null : chosen, request, variant is not null || hadVariant, true, Model: chosen);
    }

    private static string? Text(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
