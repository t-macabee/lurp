using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

internal static partial class GeneratedInputs
{
    [GeneratedRegex("a+")]
    private static partial Regex Rx();

    [GeneratedRegex("b+")]
    private static partial Regex RxProperty { get; }

    [LoggerMessage(1, LogLevel.Information, "Value is {Value}")]
    private static partial void LogValue(ILogger logger, int value);

    internal static bool RegexCaller(string text) => Rx().IsMatch(text) || RxProperty.IsMatch(text);
    internal static void LogCaller(ILogger logger) => LogValue(logger, 7);
    internal static object JsonCaller() => PayloadJson.Default.Payload;
    internal static AppOptions? BindCaller(IConfiguration configuration) => configuration.Get<AppOptions>();
    internal static object ValidateCaller() => new AppOptionsValidator().Validate(null, new AppOptions());
}

internal sealed record Payload(string Value);

[JsonSerializable(typeof(Payload))]
[JsonSerializable(typeof(Lib.SharedPayload))]
internal sealed partial class PayloadJson : JsonSerializerContext;

internal sealed class AppOptions
{
    [Required]
    public string Value { get; set; } = "ok";
}

[OptionsValidator]
internal sealed partial class AppOptionsValidator : IValidateOptions<AppOptions>;
