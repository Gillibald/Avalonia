using System.Runtime.CompilerServices;
using Avalonia.Logging;
using Avalonia.Platform;

namespace Avalonia.Media;

/// <summary>
/// A compositing feature that a backend or a drawing target cannot honor, rendered with a fallback.
/// </summary>
internal enum CompositingFallback
{
    LuminanceMask,
    LayerBlendMode,
    DrawingGroupLayer,
}

/// <summary>
/// Logs a compositing fallback once per render interface.
/// </summary>
/// <remarks>
/// A fallback repeats on every frame, so it is logged only the first time. The record of what was
/// logged belongs to the render interface: it goes away with the application that registered it,
/// and a new application with a new backend logs again.
/// </remarks>
internal sealed class CompositingFallbackWarnings
{
    private static readonly ConditionalWeakTable<IPlatformRenderInterface, CompositingFallbackWarnings> s_logged =
        new();

    private int _logged;

    public static void Log(CompositingFallback fallback, object? source, string message)
    {
        if (AvaloniaLocator.Current.GetService<IPlatformRenderInterface>() is { } renderInterface)
        {
            var logged = s_logged.GetValue(renderInterface, _ => new CompositingFallbackWarnings());
            var flag = 1 << (int)fallback;

            lock (logged)
            {
                if ((logged._logged & flag) != 0)
                    return;
                logged._logged |= flag;
            }
        }

        Logger.TryGet(LogEventLevel.Warning, LogArea.Visual)?.Log(source, message);
    }
}
