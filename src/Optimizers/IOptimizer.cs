using ESPresense.Models;

namespace ESPresense.Optimizers;

public interface IOptimizer
{
    public string Name { get; }

    /// <summary>Only tried when the device-frame gate refused a proposal before it, or when run on its own. Proposing nothing leaves no trace.</summary>
    public bool IsFallback => false;

    public OptimizationResults Optimize(OptimizationSnapshot os, Dictionary<string, NodeSettings> existingSettings);
}