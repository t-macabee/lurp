using System.ComponentModel;

namespace ExtractorGate.App;

public class PropertyChangedShapes : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    public string Title { get; set; } = "";

    public void Raise() => PropertyChanged?.Invoke(this, new("Title"));
}
