using System.Collections.Generic;
using Xunit;

namespace ExtractorGate.Tests;

public class ProviderDataTests
{
    public static IEnumerable<object[]> Data
    {
        get { yield return [ExtractorGate.App.ProviderReader.Run()]; }
        set => ExtractorGate.App.ProviderWriter.Run();
    }

    [Theory, MemberData(nameof(Data))]
    public void DataCase(int value) { }
}
