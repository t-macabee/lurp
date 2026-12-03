using Microsoft.Build.Locator;

namespace Lurp.Workspace;

/// <summary>
///     The one place that registers MSBuild in the process. It keeps the registered
///     instance, so a later caller can read the SDK that the process uses.
/// </summary>
internal static class MSBuildRegistration
{
    internal const string NoSdkMessage =
        "Indexing requires a .NET SDK that can build the target solution. Install a .NET SDK, restore the solution, and retry.";

    private static readonly object Gate = new();

    /// <summary>The instance that <see cref="RegisterOrThrow" /> registered, or <c>null</c> before registration.</summary>
    internal static VisualStudioInstance? Instance { get; private set; }

    /// <summary>
    ///     Registers the default MSBuild once and returns it. Later calls return the same instance.
    /// </summary>
    internal static VisualStudioInstance RegisterOrThrow()
    {
        lock (Gate)
        {
            if (Instance is not null)
                return Instance;

            // MSBuildLocator permits one registration per process. A registration that
            // bypassed this class leaves no instance to report.
            if (MSBuildLocator.IsRegistered)
                throw new InvalidOperationException("MSBuild was registered outside MSBuildRegistration.");

            List<VisualStudioInstance> instances;
            try
            {
                instances = MSBuildLocator.QueryVisualStudioInstances().ToList();
            }
            catch (Exception ex)
            {
                throw new WorkspaceUnreadableException(NoSdkMessage, ex);
            }

            if (instances.Count == 0) throw new WorkspaceUnreadableException(NoSdkMessage);

            Instance = MSBuildLocator.RegisterDefaults();
            return Instance;
        }
    }
}
