namespace MiniMcp;

/// <summary>Startup failed and the owner must retry disposal of the partially started runtime.</summary>
public sealed class RuntimeCleanupException : AggregateException
{
    internal RuntimeCleanupException(IAsyncDisposable resources, Exception startupError, Exception cleanupError)
        : base("MCP startup and cleanup both failed.", startupError, cleanupError)
    {
        Resources = resources;
    }

    /// <summary>The same resources on which the initial cleanup attempt failed.</summary>
    public IAsyncDisposable Resources { get; }
}
