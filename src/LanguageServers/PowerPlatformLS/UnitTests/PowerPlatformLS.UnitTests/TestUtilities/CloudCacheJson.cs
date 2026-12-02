namespace Microsoft.PowerPlatformLS.UnitTests.TestUtilities
{
    using System;
    using System.Linq;
    using System.Text.Json.Nodes;

    internal static class CloudCacheJson
    {
        internal static string CreateCache(params JsonObject[] components)
            => new JsonObject { ["$kind"] = "BotDefinition", ["entity"] = new JsonObject { ["$kind"] = "BotEntity", ["schemaName"] = "cr123_agent", ["cdsBotId"] = "00000000-0000-0000-0000-000000000010" }, ["components"] = new JsonArray(components) }.ToJsonString();

        internal static JsonObject CreateDialogComponent(Guid id, string schemaName, string dialogText)
            => new() { ["$kind"] = "DialogComponent", ["id"] = id.ToString(), ["version"] = 1, ["schemaName"] = schemaName, ["displayName"] = schemaName.Split('.').Last(), ["dialog"] = dialogText };

        internal static JsonObject CreateLegacyComponent(Guid id, string schemaName)
            => new() { ["$kind"] = "LegacyOrUnknownComponent", ["id"] = id.ToString(), ["schemaName"] = schemaName, ["componentTypeInt"] = 7, ["content"] = "# TransferCall" };

        internal static JsonObject CreateUnknownKindComponent(string schemaName)
            => new() { ["$kind"] = "FutureComponent", ["id"] = Guid.NewGuid().ToString(), ["schemaName"] = schemaName };
    }
}
