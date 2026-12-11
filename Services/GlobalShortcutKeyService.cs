using InputSharpHook;

namespace IzumiMusic.Services;

public class GlobalShortcutKeyService
{
    public static KeySubscriber KeySubscriber { get; } = new KeySubscriber();
}