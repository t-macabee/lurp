using System.Globalization;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Lurp.Tests;

public sealed class ConstantFactTests : InMemoryTestBase
{
    [Fact]
    public async Task MaxCount()
    {
        const string source = """
            using Alias = System.UInt64;
            enum E : byte { First = 7, Next, Same = First }
            class C
            {
                public const int MaxCount = 4 * 5;
                public const bool Yes = true, No = false;
                public const sbyte A = -128, B = 127;
                public const byte C1 = 0, D = 255;
                public const short F = -32768, G = 32767;
                public const ushort H = 0, I = 65535;
                public const int J = int.MinValue, K = int.MaxValue;
                public const uint L = 0, M = uint.MaxValue;
                public const long N = long.MinValue, O = long.MaxValue;
                public const Alias P = 0, Q = ulong.MaxValue;
                public const float R = -1.25f, S = float.NaN, T = float.PositiveInfinity, U = float.NegativeInfinity;
                public const double V = 2.125, W = double.NaN, X = double.PositiveInfinity, Y = double.NegativeInfinity;
                public const decimal Z = 12345678901234567890.12345678m;
                public const char Letter = 'č';
                public const string? Empty = null, Text = "雪\n\"\\";
                public static readonly int Other = 20;
                public const int Bad = Missing;
                public void Run(int count = 20) {}
            }
            """;
        var compilation = CSharpCompilation.Create("Facts", [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]);
        var field = Assert.IsAssignableFrom<IFieldSymbol>(Assert.Single(compilation.GetTypeByMetadataName("C")!.GetMembers("MaxCount")));
        Assert.True(field.IsConst && field.HasConstantValue);
        Assert.Equal(20, field.ConstantValue);

        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            var extraction = await ExtractAsync(new Dictionary<string, string> { ["Facts.cs"] = source });
            JsonElement Metadata(string id)
            {
                var declaration = Assert.Single(extraction.Result.Declarations, d => d.SymbolId.DocCommentId == id);
                return JsonSerializer.Deserialize<JsonElement>(declaration.MetadataJson!);
            }

            Assert.True(Metadata("F:C.MaxCount").GetProperty("is_const").GetBoolean());
            Assert.Equal(20, Metadata("F:C.MaxCount").GetProperty("constant_value").GetInt32());
            Dictionary<string, object?> expected = new()
            {
                ["Yes"] = true, ["No"] = false, ["A"] = -128, ["B"] = 127, ["C1"] = 0, ["D"] = 255,
                ["F"] = -32768, ["G"] = 32767, ["H"] = 0, ["I"] = 65535,
                ["J"] = int.MinValue, ["K"] = int.MaxValue, ["L"] = 0, ["M"] = uint.MaxValue,
                ["N"] = long.MinValue, ["O"] = long.MaxValue, ["P"] = 0, ["Q"] = ulong.MaxValue,
                ["R"] = -1.25, ["S"] = "NaN", ["T"] = "Infinity", ["U"] = "-Infinity",
                ["V"] = 2.125, ["W"] = "NaN", ["X"] = "Infinity", ["Y"] = "-Infinity",
                ["Z"] = 12345678901234567890.12345678m, ["Letter"] = "č", ["Empty"] = null, ["Text"] = "雪\n\"\\"
            };
            foreach (var (name, value) in expected)
                Assert.Equal(JsonSerializer.Serialize(value), Metadata("F:C." + name).GetProperty("constant_value").GetRawText());
            foreach (var (name, number) in new[] { ("First", 7), ("Next", 8), ("Same", 7) })
                Assert.Equal(number, Metadata("F:E." + name).GetProperty("constant_value").GetInt32());
            foreach (var id in new[] { "F:C.Other", "F:C.Bad", "M:C.Run(System.Int32)" })
                Assert.False(Metadata(id).TryGetProperty("constant_value", out _));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
