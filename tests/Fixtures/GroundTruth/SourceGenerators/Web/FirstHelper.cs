file class Helper
{
    internal static int Read() => 1;
}

internal static class FirstHelperCaller
{
    internal static int Call() => Helper.Read();
}
