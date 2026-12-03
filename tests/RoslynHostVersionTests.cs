using System.Reflection;
using Lurp.Workspace;
using Microsoft.CodeAnalysis;

namespace Lurp.Tests;

/// <summary>
///     Roslyn refuses an analyzer or generator that references a newer compiler than the
///     host (<c>ReferencesNewerCompiler</c>). The SDK's own generators (Razor among them)
///     reference the SDK compiler, so the hosted Roslyn must not be older than it.
/// </summary>
public sealed class RoslynHostVersionTests
{
    [Fact]
    public void HostedRoslyn_IsNotOlderThanTheRegisteredSdkCompiler()
    {
        // The loader registers MSBuild when no earlier test did; either way the
        // registration keeps the instance.
        using (new WorkspaceLoader(NullOutputSink.Instance)) { }
        var instance = IntegrationHarness.EnsureMSBuildRegistered();
        Assert.Same(instance, MSBuildRegistration.Instance);

        var sdkCompilerPath = Path.Combine(instance.MSBuildPath, "Roslyn", "bincore", "Microsoft.CodeAnalysis.dll");
        Assert.True(File.Exists(sdkCompilerPath), sdkCompilerPath);
        var sdkVersion = AssemblyName.GetAssemblyName(sdkCompilerPath).Version!;
        var hostedVersion = typeof(Compilation).Assembly.GetName().Version!;

        Assert.True(sdkVersion <= hostedVersion,
            $"The SDK compiler at '{sdkCompilerPath}' is {sdkVersion}, newer than the hosted Microsoft.CodeAnalysis {hostedVersion}. " +
            "Raise the Microsoft.CodeAnalysis package versions in Directory.Packages.props.");
    }
}
