namespace MotionStabilizer.Services;

internal static class AdaptiveStatus
{
    public static string Key { get; private set; } = "Adaptive_Off";
    public static event Action? Changed;

    public static void Set(string key)
    {
        if (key == Key) return;
        Key = key;
        Changed?.Invoke();
    }
}
