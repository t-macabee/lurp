using Microsoft.AspNetCore.Mvc;

namespace ExtractorGate.App;

public abstract class PlainParent
{
    public string OpenViaUrl(IUrlHelper url) => url.Action("Open");
}

public class PlainChildController : PlainParent
{
    public void Open() { }
}

public class UnrelatedGoodController
{
    public void Open() { }
}

public class UnrelatedStoreController
{
    public void Open() { }
}
