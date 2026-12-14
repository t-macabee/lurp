namespace ExtractorGate.App;

public interface IBoundReceiver
{
    void Run();
}

public static class GenericReceiverUse
{
    public static void Call<T>(T receiver) where T : class, IBoundReceiver => receiver.Run();
}
