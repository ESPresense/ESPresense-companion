using ESPresense.Models;
using ESPresense.Services;
using ESPresense.Utils;
using Microsoft.AspNetCore.Mvc;

namespace ESPresense.Controllers;

[Route("api/node")]
[ApiController]
public class NodeController(
    NodeSettingsStore nodeSettingsStore,
    NodeTelemetryStore nodeTelemetryStore,
    State state,
    ConfigLoader config,
    FirmwareUpdateJobService firmwareUpdateJobs,
    ILogger<NodeController> logger) : ControllerBase
{
    /// <summary>
    /// Retrieve the saved settings for a node and any runtime details available from in-memory state.
    /// </summary>
    /// <param name="id">The node identifier.</param>
    /// <returns>
    /// A <see cref="NodeSettingsDetails"/> containing the stored <see cref="NodeSettings"/> (or a new default with <paramref name="id"/> if none exist)
    /// and a list of key/value detail pairs supplied by the active node in memory (empty if the node is not present or has no details).
    /// </returns>
    [HttpGet("{id}")]
    public NodeSettingsDetails Get(string id)
    {
        var nodeSettings = nodeSettingsStore.Get(id);
        var details = new List<KeyValuePair<string, string>>();
        if (nodeSettings?.Id != null && state.Nodes.TryGetValue(id, out var node))
            details.AddRange(node.GetDetails());
        return new NodeSettingsDetails(nodeSettings ?? new NodeSettings(id), details);
    }

    [HttpPut("{id}")]
    public Task Set(string id, [FromBody] NodeSettings ds)
    {
        ds.Id = id;
        // {@ds} is Serilog destructuring: the settings become a structured object in the log event rather than
        // NodeSettings.ToString(). Under a provider without destructuring the @ is a no-op; keep it.
        logger.LogInformation("Set {id} {@ds}", LogSanitizer.Strip(id), ds);
        return nodeSettingsStore.Set(id, ds);
    }

    [HttpPost("{id}/update")]
    public async Task<IActionResult> Update(string id, [FromBody] NodeUpdate? ds = null)
    {
        if (!firmwareUpdateJobs.IsValidNodeUpdateUrl(ds?.Url))
            return BadRequest("Only ESPresense GitHub URLs are allowed");

        await nodeSettingsStore.Update(id, ds?.Url);
        return NoContent();
    }

    [HttpPost("{id}/restart")]
    public async Task Restart(string id)
    {
        await nodeSettingsStore.Restart(id);
    }

    /// <summary>
    /// Deletes a node and its associated data.
    /// </summary>
    /// <remarks>
    /// Removes persisted node settings and telemetry for the given node id and removes the node from in-memory state.
    /// </remarks>
    /// <param name="id">Identifier of the node to delete.</param>
    /// <returns>HTTP 204 No Content on success.</returns>
    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(string id)
    {
        await nodeSettingsStore.Delete(id);
        await nodeTelemetryStore.Delete(id);
        state.Nodes.TryRemove(id, out _);
        return NoContent();
    }

    /// <summary>
    /// The node's entry in config.yaml's <c>nodes:</c> list, or 404 when it has none (a node only discovered over MQTT).
    /// </summary>
    [HttpGet("{id}/config")]
    public ActionResult<NodeConfig> GetConfig(string id)
    {
        var entry = config.Config?.Nodes?.FirstOrDefault(n => Is(n, id));
        return entry == null ? NotFound() : NodeConfig.From(entry);
    }

    /// <summary>
    /// Adds a node to config.yaml's <c>nodes:</c> list. 409 when a node with that id is already there.
    /// </summary>
    [HttpPost("config")]
    public Task<ActionResult<NodeConfig>> AddConfig([FromBody] NodeConfig value) => SaveConfig(null, value);

    /// <summary>
    /// Replaces the node's entry in config.yaml's <c>nodes:</c> list, or adds one for a node that has none (one
    /// only discovered over MQTT). The body is the whole entry; its id may differ from <paramref name="id"/> to
    /// rename the node. The section is rewritten, so comments inside it are lost.
    /// </summary>
    [HttpPut("{id}/config")]
    public Task<ActionResult<NodeConfig>> SetConfig(string id, [FromBody] NodeConfig value) => SaveConfig(id, value);

    private async Task<ActionResult<NodeConfig>> SaveConfig(string? id, NodeConfig value)
    {
        var entry = new ConfigNode
        {
            Id = string.IsNullOrWhiteSpace(value.Id) ? null : value.Id.Trim(),
            Name = string.IsNullOrWhiteSpace(value.Name) ? null : value.Name.Trim(),
            Point = value.Point,
            // Null is the default, every floor; an empty list is a node on none of them. Keep the two apart.
            Floors = value.Floors,
            Stationary = value.Stationary,
            Calibrate = value.Calibrate,
            Antenna = string.IsNullOrWhiteSpace(value.Antenna) ? null : value.Antenna.Trim()
        };
        if (entry.Id == null && entry.Name == null)
            return BadRequest(new { error = "A node needs an id or a name." });
        if (entry.Point != null && (entry.Point.Length != 3 || !entry.Point.All(double.IsFinite)))
            return BadRequest(new { error = "A position needs x, y and z; leave all three empty for a node without one." });
        var unknownFloor = entry.Floors?.FirstOrDefault(f => config.Config?.Floors.Any(cf => string.Equals(cf.GetId(), f, StringComparison.OrdinalIgnoreCase)) != true);
        if (unknownFloor != null)
            return BadRequest(new { error = $"Unknown floor '{unknownFloor}'." });

        try
        {
            await config.UpdateNodesAsync(nodes =>
            {
                var index = id == null ? -1 : nodes.FindIndex(n => Is(n, id));
                if (index >= 0) nodes[index] = entry;
                else nodes.Add(entry); // a duplicate id is refused by UpdateNodesAsync
            });
        }
        catch (InvalidOperationException ex)
        {
            return Conflict(new { error = ex.Message });
        }

        // Renamed: the old id is no longer configured. If the node is still out there under it, it is rediscovered.
        if (id != null && !Is(entry, id)) state.Nodes.TryRemove(id, out _);
        logger.LogInformation("Saved node {id} to config.yaml", LogSanitizer.Strip(entry.GetId()));
        return NodeConfig.From(entry);
    }

    /// <summary>
    /// Removes the node's entry from config.yaml. The node is dropped from memory too, so it loses its position;
    /// one that is still reporting comes back as a discovered node.
    /// </summary>
    [HttpDelete("{id}/config")]
    public async Task<IActionResult> DeleteConfig(string id)
    {
        if (config.Config?.Nodes?.Any(n => Is(n, id)) != true) return NotFound();
        await config.UpdateNodesAsync(nodes => nodes.RemoveAll(n => Is(n, id)));
        state.Nodes.TryRemove(id, out _);
        logger.LogInformation("Removed node {id} from config.yaml", LogSanitizer.Strip(id));
        return NoContent();
    }

    private static bool Is(ConfigNode node, string id) => string.Equals(node.GetId(), id, StringComparison.OrdinalIgnoreCase);

    /// <summary>One entry of config.yaml's <c>nodes:</c> list, as the node editor reads and writes it.</summary>
    public class NodeConfig
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public double[]? Point { get; set; }
        public string[]? Floors { get; set; }
        public bool Stationary { get; set; } = true;
        public bool Calibrate { get; set; } = true;
        public string? Antenna { get; set; }

        internal static NodeConfig From(ConfigNode node) => new()
        {
            Id = node.GetId(), Name = node.Name, Point = node.Point, Floors = node.Floors,
            Stationary = node.Stationary, Calibrate = node.Calibrate, Antenna = node.Antenna
        };
    }

    public class NodeUpdate
    {
        public string? Url { get; set; }
    }

    public readonly record struct NodeSettingsDetails(NodeSettings? settings, IList<KeyValuePair<string, string>> details);
}
