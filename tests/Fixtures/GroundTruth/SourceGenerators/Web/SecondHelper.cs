file class Helper
{
    internal static int Read() => 1;
}

internal static class SecondHelperCaller
{
    internal static int Call() => Helper.Read();
}
