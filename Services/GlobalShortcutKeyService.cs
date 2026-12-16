using InputSharpHook;

namespace Lunote.Services;

public class GlobalShortcutKeyService
{
    public static KeySubscriber KeySubscriber { get; } = new KeySubscriber();
}