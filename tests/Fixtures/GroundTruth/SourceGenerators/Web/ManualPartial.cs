internal partial class ManualPartial
{
    internal partial int Block { get; }
    internal partial int Expression { get; }
    internal partial event Action Changed;

    private static int ReadBlock() => 1;
    private static int ReadExpression() => 2;
    private static void Subscribe() { }
}
