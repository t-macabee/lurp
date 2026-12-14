using Microsoft.AspNetCore.Mvc;

namespace ExtractorGate.App;

public class AmbientController
{
    public void List() { }

    public string Use(IUrlHelper url) => url.Action("List");
}

public class StoreController
{
    public void List() { }
}

public class OtherController
{
    public void List() { }
}

public abstract class AbstractApiController : ControllerBase
{
    public void Back() => RedirectToAction("Open");
}

public class GoodController : AbstractApiController
{
    public new void Open() { }
}

[NonController]
public class BadController : AbstractApiController
{
    public new void Open() { }
}

public class HidingApiController : ControllerBase
{
    public new string RedirectToAction(string actionName, string controllerName) => "";

    public string ShadowCall() => RedirectToAction("List", "Store");
}
