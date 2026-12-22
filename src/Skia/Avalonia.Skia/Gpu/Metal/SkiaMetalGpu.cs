using System;
using System.Collections.Generic;
using Avalonia.Metal;
using Avalonia.Platform;
using Avalonia.Platform.Surfaces;
using SkiaSharp;

namespace Avalonia.Skia.Metal;

internal class SkiaMetalGpu : ISkiaGpu
{
    private GRContext? _context;
    private readonly IMetalDevice _device;
    private readonly SkiaMetalExternalObjectsFeature? _externalObjects;
    private readonly MetalUpdatableTextureFeature? _updatableTextures;

    internal GRContext GrContext => _context ?? throw new ObjectDisposedException(nameof(SkiaMetalGpu));

    public SkiaMetalGpu(IMetalDevice device, long? maxResourceBytes, bool? useStencilBuffers = null,
        bool residentGlyphPages = true)
    {
        var avoidStencilBuffers = SkiaOptions.ShouldAvoidStencilBuffers(useStencilBuffers);
        _context = GRContext.CreateMetal(
                       new GRMtlBackendContext { DeviceHandle = device.Device, QueueHandle = device.CommandQueue, },
                       new GRContextOptions { AvoidStencilBuffers = avoidStencilBuffers })
                   ?? throw new InvalidOperationException("Unable to create GRContext from Metal device.");
        _device = device;
        if (device.TryGetFeature<IMetalExternalObjectsFeature>() is { } externalObjects)
            _externalObjects = new SkiaMetalExternalObjectsFeature(this, externalObjects);
        if (maxResourceBytes.HasValue)
            _context.SetResourceCacheLimit(maxResourceBytes.Value);
        _updatableTextures = MetalUpdatableTextureFeature.TryCreate(_context, device.Device);
        SkiaUpdatableTextures.Register(_context, _updatableTextures, residentPages: residentGlyphPages);
    }

    public void Dispose()
    {
        if (_context is not null)
        {
            SkiaUpdatableTextures.Register(_context, null);
        }

        _context?.Dispose();
        _context = null;
        _updatableTextures?.Dispose();
    }

    public object? TryGetFeature(Type featureType)
    {
        if (featureType == typeof(IExternalObjectsHandleWrapRenderInterfaceContextFeature))
            return _device.TryGetFeature(featureType);
        if (featureType == typeof(IExternalObjectsRenderInterfaceContextFeature))
            return _externalObjects;
        if (featureType == typeof(ISkiaUpdatableTextureFeature))
            return _updatableTextures;
        return null;
    }

    public bool IsLost => false;
    public IDisposable EnsureCurrent() => _device.EnsureCurrent();
    public IPlatformGraphicsContext? PlatformGraphicsContext => _device;

    public IScopedResource<GRContext> TryGetGrContext() =>
        ScopedResource<GRContext>.Create(GrContext, EnsureCurrent().Dispose);

    public ISkiaGpuRenderTarget? TryCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
    {
        foreach (var surface in surfaces)
        {
            if (surface is IMetalPlatformSurface metalSurface)
            {
                var target = metalSurface.CreateMetalRenderTarget(_device);
                return new SkiaMetalRenderTarget(this, target);
            }
        }

        return null;
    }

    public bool IsReadyToCreateRenderTarget(IEnumerable<IPlatformRenderSurface> surfaces)
    {
        foreach (var surface in surfaces)
        {
            if (surface is IMetalPlatformSurface)
            {
                return surface.IsReady;
            }
        }

        return false;
    }

    public class SkiaMetalRenderTarget : ISkiaGpuRenderTarget
    {
        private readonly SkiaMetalGpu _gpu;
        private IMetalPlatformSurfaceRenderTarget? _target;

        public SkiaMetalRenderTarget(SkiaMetalGpu gpu, IMetalPlatformSurfaceRenderTarget target)
        {
            _gpu = gpu;
            _target = target;
        }

        public void Dispose()
        {
            _target?.Dispose();
            _target = null;
        }

        // The window's stripes, as the other window targets declare them: text asked for
        // subpixel rendering gets it; unspecified text follows the platform's choice.
        private static readonly SKSurfaceProperties s_surfaceProperties = new(SKPixelGeometry.RgbHorizontal);

        public ISkiaGpuRenderSession BeginRenderingSession(IRenderTarget.RenderTargetSceneInfo sceneInfo)
        {
            IMetalPlatformSurfaceRenderingSession? session = null;
            GRBackendRenderTarget? backendTarget = null;
            SKSurface? surface = null;
            var success = false;
            try
            {
                session = (_target ?? throw new ObjectDisposedException(nameof(SkiaMetalRenderTarget))).BeginRendering(sceneInfo);
                backendTarget = new GRBackendRenderTarget(session.Size.Width, session.Size.Height,
                    new GRMtlTextureInfo(session.Texture));

                surface = SKSurface.Create(_gpu._context!, backendTarget,
                    session.IsYFlipped ? GRSurfaceOrigin.BottomLeft : GRSurfaceOrigin.TopLeft,
                    SKColorType.Bgra8888, s_surfaceProperties);

                var result = new SkiaMetalRenderSession(_gpu, surface, session, backendTarget);
                success = true;
                return result;
            }
            finally
            {
                if (!success)
                {
                    surface?.Dispose();
                    backendTarget?.Dispose();
                    session?.Dispose();
                }
            }
        }

        public PlatformRenderTargetState State => _target?.State ?? PlatformRenderTargetState.Disposed;
    }
    
    internal class SkiaMetalRenderSession : ISkiaGpuRenderSession
    {
        private readonly SkiaMetalGpu _gpu;
        private SKSurface? _surface;
        private IMetalPlatformSurfaceRenderingSession? _session;
        private GRBackendRenderTarget? _backendTarget;
        private readonly AutoReleasePool _autoReleasePool;

        public SkiaMetalRenderSession(SkiaMetalGpu gpu,
            SKSurface surface,
            IMetalPlatformSurfaceRenderingSession session,
            GRBackendRenderTarget backendTarget)
        {
            _autoReleasePool = new AutoReleasePool();
            _gpu = gpu;
            _surface = surface;
            _session = session;
            _backendTarget = backendTarget;
        }

        public void Dispose()
        {
            try
            {
                _surface?.Canvas.Flush();
                _surface?.Flush();
                _gpu._context?.Flush();

                _surface?.Dispose();
                _surface = null;
                _session?.Dispose();
            }
            finally
            {
                _session = null;
                _backendTarget?.Dispose();
                _backendTarget = null;

                _autoReleasePool.Dispose();
            }
        }

        public GRContext GrContext => _gpu._context!;
        public SKSurface SkSurface => _surface!;
        public double ScaleFactor => _session!.Scaling;

        public GRSurfaceOrigin SurfaceOrigin =>
            _session!.IsYFlipped ? GRSurfaceOrigin.BottomLeft : GRSurfaceOrigin.TopLeft;
    }


    public ISkiaSurface? TryCreateSurface(PixelSize size, ISkiaGpuRenderSession? session) => null;
}
