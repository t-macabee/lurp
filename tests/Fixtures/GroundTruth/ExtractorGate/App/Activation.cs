using System;

namespace ExtractorGate.App;

public sealed class ActivationTarget
{
    public ActivationTarget() { }
    public ActivationTarget(int value) { }
}

public static class Activation
{
    public static ActivationTarget Generic() => Activator.CreateInstance<ActivationTarget>();
    public static object Parameterless() => Activator.CreateInstance(typeof(ActivationTarget));
    public static object AllPublic() => Activator.CreateInstance(typeof(ActivationTarget), 1);
    public static object Variable(Type type) => Activator.CreateInstance(type);
    public static Lazy<ActivationTarget> Deferred() => new();
}
