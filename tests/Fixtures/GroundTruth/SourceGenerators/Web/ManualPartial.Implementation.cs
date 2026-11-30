internal partial class ManualPartial
{
    internal partial int Block
    {
        get { return ReadBlock(); }
    }

    internal partial int Expression => ReadExpression();

    internal partial event Action Changed
    {
        add { Subscribe(); }
        remove { }
    }
}
