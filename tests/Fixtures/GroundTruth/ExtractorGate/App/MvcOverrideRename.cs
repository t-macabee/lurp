using Microsoft.AspNetCore.Mvc;

namespace ExtractorGate.App;

public class RenameController : ControllerBase
{
    public override RedirectToActionResult RedirectToAction(
        string? destination, string? location, object? values, string? fragment)
        => base.RedirectToAction(destination, location, values, fragment);

    public object CallOverride() => RedirectToAction("List", "Store", null, null);

    public object CallBase() => base.RedirectToAction("List", "Store", null, null);
}
