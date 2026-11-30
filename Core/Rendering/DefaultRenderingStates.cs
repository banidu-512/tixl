using System;
using T3.Graphics.Compat;
using T3.Core.Resource;

using System.Numerics;

namespace T3.Core.Rendering;

/// <summary>
/// A helper class to generate and provide reusable default states for various DX rendering states
/// </summary>
public static class DefaultRenderingStates
{
    private static DepthStencilState _defaultDepthStencilState;

    public static DepthStencilState DefaultDepthStencilState
    {
        get
        {
            if (_defaultDepthStencilState == null && ResourceManager.Device != null)
            {
                var depthStencilDescription = new DepthStencilStateDescription
                                                  {
                                                      IsDepthEnabled = true,
                                                      DepthWriteMask = DepthWriteMask.All,
                                                      DepthComparison = Comparison.Less,
                                                      StencilReadMask = 255,
                                                      StencilWriteMask = 255
                                                  };
                _defaultDepthStencilState = new DepthStencilState(ResourceManager.Device, depthStencilDescription);
            }

            return _defaultDepthStencilState;
        }
    }

    private static DepthStencilState _disabledDepthStencilState;

    public static DepthStencilState DisabledDepthStencilState
    {
        get
        {
            if (_disabledDepthStencilState == null && ResourceManager.Device != null)
            {
                var depthStencilDescription = new DepthStencilStateDescription
                                                  {
                                                      IsDepthEnabled = false
                                                  };
                _disabledDepthStencilState = new DepthStencilState(ResourceManager.Device, depthStencilDescription);
            }

            return _disabledDepthStencilState;
        }
    }

    private static BlendState _defaultBlendState;
    public static BlendState DefaultBlendState
    {
        get
        {
            if (_defaultBlendState == null && ResourceManager.Device != null)
            {
                var blendStateDescription = new BlendStateDescription();
                blendStateDescription.RenderTarget[0].IsBlendEnabled = true;
                blendStateDescription.RenderTarget[0].SourceBlend = BlendOption.SourceAlpha;
                blendStateDescription.RenderTarget[0].DestinationBlend = BlendOption.InverseSourceAlpha;
                blendStateDescription.RenderTarget[0].BlendOperation = BlendOperation.Add;
                blendStateDescription.RenderTarget[0].SourceAlphaBlend = BlendOption.One;
                blendStateDescription.RenderTarget[0].DestinationAlphaBlend = BlendOption.InverseSourceAlpha;
                blendStateDescription.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
                blendStateDescription.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.All;
                blendStateDescription.AlphaToCoverageEnable = false;
                _defaultBlendState = new BlendState(ResourceManager.Device, blendStateDescription);
            }

            return _defaultBlendState;
        }
    }

    private static BlendState _disabledBlendState;

    public static BlendState DisabledBlendState
    {
        get
        {
            if (_disabledBlendState == null && ResourceManager.Device != null)
            {
                var blendStateDescription = new BlendStateDescription();
                blendStateDescription.RenderTarget[0].IsBlendEnabled = false;
                blendStateDescription.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.All;
                _disabledBlendState = new BlendState(ResourceManager.Device, blendStateDescription);
            }

            return _disabledBlendState;
        }
    }

    
    private static BlendState _additiveBlendState;
    public static BlendState AdditiveBlendState
    {
        get
        {
            if (_additiveBlendState == null && ResourceManager.Device != null)
            {
                var blendStateDescription = new BlendStateDescription();
                blendStateDescription.RenderTarget[0].IsBlendEnabled = true;
                blendStateDescription.RenderTarget[0].SourceBlend = BlendOption.SourceAlpha;
                blendStateDescription.RenderTarget[0].DestinationBlend = BlendOption.One;
                blendStateDescription.RenderTarget[0].BlendOperation = BlendOperation.Add;
                
                blendStateDescription.RenderTarget[0].SourceAlphaBlend = BlendOption.One;
                blendStateDescription.RenderTarget[0].DestinationAlphaBlend = BlendOption.InverseSourceAlpha;
                blendStateDescription.RenderTarget[0].AlphaBlendOperation = BlendOperation.Add;
                
                blendStateDescription.RenderTarget[0].RenderTargetWriteMask = ColorWriteMaskFlags.All;
                blendStateDescription.AlphaToCoverageEnable = false;
                _additiveBlendState = new BlendState(ResourceManager.Device, blendStateDescription);
            }

            return _additiveBlendState;
        }
    }
    
    
    public static Vector4 DefaultBlendFactor => new(1, 1, 1, 1);

    private static RasterizerState _defaultRasterizerState;

    public static RasterizerState DefaultRasterizerState
    {
        get
        {
            if (_defaultRasterizerState == null && ResourceManager.Device != null)
            {
                var desc = new RasterizerStateDescription
                               {
                                   FillMode = FillMode.Solid,
                                   CullMode = CullMode.Back,
                                   IsDepthClipEnabled = true
                               };
                _defaultRasterizerState = new RasterizerState(ResourceManager.Device, desc);
            }

            return _defaultRasterizerState;
        }
    }

    private static SamplerState _defaultSamplerState;

    public static SamplerState DefaultSamplerState
    {
        get
        {
            if (_defaultSamplerState == null && ResourceManager.Device != null)
            {
                var desc = new SamplerStateDescription
                               {
                                   Filter = Filter.MinMagMipPoint,
                                   AddressU = TextureAddressMode.Clamp,
                                   AddressV = TextureAddressMode.Clamp,
                                   AddressW = TextureAddressMode.Clamp,
                                   MaximumAnisotropy = 16,
                                   ComparisonFunction = Comparison.Never,
                                   MaximumLod = Single.MaxValue
                               };

                _defaultSamplerState = new SamplerState(ResourceManager.Device, desc);
            }

            return _defaultSamplerState;
        }
    }

    private static RasterizerState _cullNoneRasterizerState;

    /// <summary>Rasterizes both windings: offscreen utility passes (laser camera, output
    /// compositor) draw arbitrary scene content whose quads can be mirrored or crossed.</summary>
    public static RasterizerState CullNoneRasterizerState
    {
        get
        {
            if (_cullNoneRasterizerState == null || _cullNoneRasterizerState.IsDisposed)
            {
                _cullNoneRasterizerState = new RasterizerState(ResourceManager.Device,
                                                               new RasterizerStateDescription
                                                                   {
                                                                       FillMode = FillMode.Solid,
                                                                       CullMode = CullMode.None,
                                                                       IsDepthClipEnabled = true,
                                                                   });
            }

            return _cullNoneRasterizerState;
        }
    }

    private static DepthStencilState _lessEqualDepthStencilState;

    /// <summary>Depth test with LessEqual: 2D layers legitimately sit at the far plane, where a
    /// strict Less against the cleared 1.0 silently swallows every one of their pixels.</summary>
    public static DepthStencilState LessEqualDepthStencilState
    {
        get
        {
            if (_lessEqualDepthStencilState == null || _lessEqualDepthStencilState.IsDisposed)
            {
                _lessEqualDepthStencilState = new DepthStencilState(ResourceManager.Device,
                                                                    new DepthStencilStateDescription
                                                                        {
                                                                            IsDepthEnabled = true,
                                                                            DepthWriteMask = DepthWriteMask.All,
                                                                            DepthComparison = Comparison.LessEqual,
                                                                            StencilReadMask = 255,
                                                                            StencilWriteMask = 255
                                                                        });
            }

            return _lessEqualDepthStencilState;
        }
    }
}
