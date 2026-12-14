using Microsoft.AspNetCore.Mvc;

namespace ExtractorGate.App;

public class PocoReflectionController
{
    public void List() { }
}

public class ControllerReflectionCaller : ControllerBase
{
    public void Go()
    {
        RedirectToAction("List", "PocoReflection");
    }
}
