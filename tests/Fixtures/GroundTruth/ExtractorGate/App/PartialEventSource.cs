namespace ExtractorGate.App;

public partial class PartialEventSource
{
    public partial event Action Changed;
}

public partial class PartialEventSource
{
    public partial event Action Changed
    {
        add { OnSubscribe(); }
        remove { }
    }

    private static void OnSubscribe() { }
}
