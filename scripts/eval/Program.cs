using System.Text.Json;

namespace Lurp.Eval;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        if (args.Length == 0)
        {
            await Console.Error.WriteLineAsync("usage: eval <proxy|run|score|probe|validate|report|replay> [options]");
            return 1;
        }
        try
        {
            return args[0] switch
            {
                "proxy" => await EvalProxy.RunAsync(args[1..]),
                "run" => await EvalAgentRunner.RunCommandAsync(args[1..]),
                "score" => await ScoreCommand(args[1..]),
                "probe" => await EvalProber.RunCommandAsync(args[1..]),
                "validate" => await EvalValidator.RunCommandAsync(args[1..]),
                "report" => await EvalReporter.RunCommandAsync(args[1..]),
                "replay" => await EvalReplayer.RunCommandAsync(args[1..]),
                _ => throw new EvalException($"unknown subcommand: {args[0]}")
            };
        }
        catch (EvalException ex)
        {
            await Console.Error.WriteLineAsync(ex.Message);
            return 1;
        }
    }

    private static async Task<int> ScoreCommand(string[] args)
    {
        var score = await EvalScorer.ScoreCommandAsync(args);
        return score.NoAnswer ? 0 : 0;
    }
}
