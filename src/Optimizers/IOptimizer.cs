using ESPresense.Models;

namespace ESPresense.Optimizers;

public interface IOptimizer
{
    public string Name { get; }

    /// <summary>Only tried when no proposal before it in the cycle was accepted; proposing nothing then leaves no trace.</summary>
    public bool IsFallback => false;

    public OptimizationResults Optimize(OptimizationSnapshot os, Dictionary<string, NodeSettings> existingSettings);
}