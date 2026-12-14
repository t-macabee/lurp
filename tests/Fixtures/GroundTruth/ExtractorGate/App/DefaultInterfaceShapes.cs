namespace ExtractorGate.App;

public interface IGateGreeter
{
    void Greet();
}

public interface IGatePolite : IGateGreeter
{
    void IGateGreeter.Greet() { }
}
