namespace ExtractorGate.App;

public class NameOfShadow
{
    private readonly int field = 1;
    private string nameof(int x) => "";
    public string Use() => nameof(field);
}
