namespace Lurp.Shared;

[Flags]
internal enum TestFramework
{
    None = 0,
    Xunit = 1,
    NUnit = 2,
    MSTest = 4,
    TUnit = 8
}

internal static class TestFrameworks
{
    internal const string FrameworkAssembliesText =
        "Microsoft.VisualStudio.TestPlatform.ObjectModel, Microsoft.Testing.Platform, xunit.core, xunit.v3.core, nunit.framework, Microsoft.VisualStudio.TestPlatform.TestFramework, MSTest.TestFramework, TUnit.Core";

    internal static readonly string[] FrameworkAssemblySimpleNames =
        FrameworkAssembliesText.Split(", ");

    private static readonly HashSet<string> FrameworkAssemblySet =
        new(FrameworkAssemblySimpleNames, StringComparer.Ordinal);

    internal static readonly (TestFramework Framework, string[] AttributeNames)[] TestAttributeGroups =
    [
        (TestFramework.Xunit, ["Xunit.FactAttribute"]),
        (TestFramework.NUnit,
        [
            "NUnit.Framework.TestAttribute",
            "NUnit.Framework.TestCaseAttribute",
            "NUnit.Framework.TestCaseSourceAttribute",
            "NUnit.Framework.TheoryAttribute"
        ]),
        (TestFramework.MSTest, ["Microsoft.VisualStudio.TestTools.UnitTesting.TestMethodAttribute"]),
        (TestFramework.TUnit, ["TUnit.Core.TestAttribute"])
    ];

    internal static readonly string[] TestAttributeMetadataNames =
        TestAttributeGroups.SelectMany(group => group.AttributeNames).ToArray();

    internal const string NUnitOneTimeSetup = "NUnit.Framework.OneTimeSetUpAttribute";

    internal static readonly string[] SetupAttributeMetadataNames =
    [
        "NUnit.Framework.SetUpAttribute",
        NUnitOneTimeSetup,
        "Microsoft.VisualStudio.TestTools.UnitTesting.TestInitializeAttribute",
        "Microsoft.VisualStudio.TestTools.UnitTesting.ClassInitializeAttribute"
    ];

    internal static bool IsTestProjectReferenceSet(IEnumerable<string> referenceSimpleNames)
    {
        foreach (var name in referenceSimpleNames)
        {
            if (FrameworkAssemblySet.Contains(name))
                return true;
        }

        return false;
    }
}
