using System.Numerics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using Avalonia.Threading;
using HD2Mimnt.Core.ModelPreview;
using HD2Mimnt.UI.ViewModels;

namespace HD2Mimnt.UI.Controls;

public sealed class ModelPreviewViewport : OpenGlControlBase
{
    public static readonly StyledProperty<ModelPreviewScene?> SceneProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, ModelPreviewScene?>(nameof(Scene));
    public static readonly StyledProperty<bool> WireframeProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, bool>(nameof(Wireframe));
    public static readonly StyledProperty<bool> UseTexturesProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, bool>(nameof(UseTextures), true);
    public static readonly StyledProperty<bool> UseAlphaProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, bool>(nameof(UseAlpha));
    public static readonly StyledProperty<bool> ShowGridProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, bool>(nameof(ShowGrid), true);
    public static readonly StyledProperty<bool> ShowBonesProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, bool>(nameof(ShowBones));
    public static readonly StyledProperty<ModelPreviewBoneRow?> SelectedBoneProperty =
        AvaloniaProperty.Register<ModelPreviewViewport, ModelPreviewBoneRow?>(nameof(SelectedBone));

    private static readonly Vector3[] BoneColors =
    [
        new(0.15f, 0.85f, 1.0f),
        new(1.0f, 0.62f, 0.12f),
        new(1.0f, 0.3f, 0.85f),
        new(0.55f, 1.0f, 0.25f),
        new(1.0f, 0.9f, 0.25f)
    ];

    private const float FieldOfView = MathF.PI / 4;
    private const int PackedLayoutNormalAoRough = 1;
    private const int PackedLayoutNormalRoughOpacity = 2;
    private const float DefaultYaw = MathF.PI + 0.45f;
    private const float DefaultPitch = 0.22f;
    private readonly List<GpuMesh> _meshes = [];
    private readonly List<BoneOverlay> _boneOverlays = [];
    private readonly Dictionary<ModelPreviewMesh, GpuMesh> _meshCache = [];
    private readonly Dictionary<ulong, GpuTexture> _textures = [];
    private GpuMesh? _boneMarker;
    private ModelPreviewBoneRow? _boneMarkerSource;
    private bool _boneMarkerDirty;
    private IReadOnlyDictionary<ulong, TexturePreviewData>? _uploadedTextures;
    private GlApi? _api;
    private GpuMesh? _grid;
    private int _program;
    private int _depthBuffer;
    private int _depthWidth;
    private int _depthHeight;
    private int _modelLocation;
    private int _viewLocation;
    private int _projectionLocation;
    private int _normalLocation;
    private int _texturedLocation;
    private int _alphaPassLocation;
    private int _opaqueOverrideLocation;
    private int _unlitLocation;
    private int _emissiveTexturedLocation;
    private int _normalPackedLayoutLocation;
    private int _metalRoughAoTexturedLocation;
    private int _colorAlphaMetalLocation;
    private int _matcapTexturedLocation;
    private int _pluginShaderLocation;
    private readonly int[] _pluginTextureLocations = new int[ModelPreviewMaterialShaderExtension.MaxTexturesPerMaterial];
    private string? _programPluginSource;
    private bool _pluginShaderCompiled;
    private int _eyeLocation;
    private int _colorLocation;
    private bool _sceneDirty = true;
    private bool _failed;
    private bool _cameraFitted;
    private bool _resetPending;
    private Vector3 _boundsCenter;
    private float _boundsRadius = 1;
    private float _groundY;
    private Matrix4x4 _model = Matrix4x4.Identity;
    private Matrix4x4 _normal = Matrix4x4.Identity;
    private Matrix4x4 _gridModel = Matrix4x4.Identity;
    private Vector3 _target;
    private float _distance = 4;
    private float _yaw = DefaultYaw;
    private float _pitch = DefaultPitch;
    private IPointer? _dragPointer;
    private Point _lastPointerPosition;
    private bool _panning;
    private bool _pixelsReleased;
    private bool _reloadRequested;

    public ModelPreviewScene? Scene { get => GetValue(SceneProperty); set => SetValue(SceneProperty, value); }
    public bool Wireframe { get => GetValue(WireframeProperty); set => SetValue(WireframeProperty, value); }
    public bool UseTextures { get => GetValue(UseTexturesProperty); set => SetValue(UseTexturesProperty, value); }
    public bool UseAlpha { get => GetValue(UseAlphaProperty); set => SetValue(UseAlphaProperty, value); }
    public bool ShowGrid { get => GetValue(ShowGridProperty); set => SetValue(ShowGridProperty, value); }
    public bool ShowBones { get => GetValue(ShowBonesProperty); set => SetValue(ShowBonesProperty, value); }
    public ModelPreviewBoneRow? SelectedBone { get => GetValue(SelectedBoneProperty); set => SetValue(SelectedBoneProperty, value); }

    public event Action<string>? RenderFailed;

    /// <summary>贴图全部上传 GPU 后触发；ViewModel 随即释放 CPU 像素，原版分辨率不再长期双份占用。</summary>
    public event Action<IReadOnlyDictionary<ulong, TexturePreviewData>>? TexturesUploaded;

    /// <summary>GL 上下文重建后 CPU 像素已被释放，需要重新加载贴图。</summary>
    public event Action? TextureReloadRequired;

    public override void Render(Avalonia.Media.DrawingContext context)
    {
        base.Render(context);
        // 组合器中的 GL 表面不生成控件命中区域。
        context.FillRectangle(Avalonia.Media.Brushes.Transparent, new Rect(Bounds.Size));
    }

    public void ResetCamera()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(ResetCamera);
            return;
        }

        _yaw = DefaultYaw;
        _pitch = DefaultPitch;
        _resetPending = true;
        if (!_sceneDirty && _cameraFitted)
        {
            FitCamera();
            _resetPending = false;
        }
        RequestNextFrameRendering();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SceneProperty)
        {
            _sceneDirty = true;
            _failed = false;
            if (Scene is null)
            {
                _cameraFitted = false;
                // 立即断开 CPU 像素字典引用，重新预览前就能回收上一代贴图；
                // GPU 纹理仍由下一次渲染的 DeleteGpuResources 释放。
                _uploadedTextures = null;
            }
            RequestNextFrameRendering();
        }
        else if (change.Property == WireframeProperty || change.Property == UseTexturesProperty ||
                 change.Property == UseAlphaProperty || change.Property == ShowGridProperty ||
                 change.Property == ShowBonesProperty || change.Property == BoundsProperty)
        {
            RequestNextFrameRendering();
        }
        else if (change.Property == SelectedBoneProperty)
        {
            _boneMarkerDirty = true;
            RequestNextFrameRendering();
        }
    }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        ForgetGpuResources();
        _failed = false;
        _sceneDirty = true;
        try
        {
            if (GlVersion.Major < 3)
                throw new NotSupportedException(gl.Version);
            _api = new GlApi(gl);
        }
        catch (Exception ex)
        {
            _failed = true;
            ReportFailure(ex);
        }
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_api is not { } api)
            return;

        GlState? state = null;
        var attachedDepth = false;
        try
        {
            state = new GlState(gl, api);
            gl.BindFramebuffer(Gl.Framebuffer, fb);
            var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            var width = Math.Max(1, (int)Math.Ceiling(Bounds.Width * scale));
            var height = Math.Max(1, (int)Math.Ceiling(Bounds.Height * scale));
            gl.Viewport(0, 0, width, height);
            gl.Disable(Gl.ScissorTest);
            gl.Disable(Gl.StencilTest);
            gl.Disable(Gl.CullFace);
            gl.Disable(Gl.Blend);
            gl.Disable(Gl.RasterizerDiscard);
            gl.Disable(Gl.PolygonOffsetFill);
            api.ColorMask(1, 1, 1, 1);
            api.LineWidth(1);
            api.BlendEquationSeparate(Gl.FuncAdd, Gl.FuncAdd);
            gl.DepthMask(1);
            gl.ClearColor(0, 0, 0, 0);
            gl.Clear(Gl.ColorBufferBit);

            if (Scene is not { } scene)
            {
                DeleteGpuResources(gl);
                _sceneDirty = false;
                return;
            }
            if (_failed)
                return;

            EnsureProgram(gl, api, scene);
            if (_sceneDirty)
            {
                UploadScene(gl, api, scene);
                _sceneDirty = false;
            }
            if (_meshes.Count == 0)
                return;

            attachedDepth = AttachDepthBuffer(gl, api, width, height);
            if (gl.CheckFramebufferStatus(Gl.Framebuffer) != Gl.FramebufferComplete)
                throw new InvalidOperationException(nameof(Gl.FramebufferComplete));
            gl.Enable(Gl.DepthTest);
            gl.DepthFunc(Gl.Lequal);
            gl.ClearDepth(1);
            gl.Clear(Gl.DepthBufferBit);

            var eye = _target + OrbitDirection() * _distance;
            var view = Matrix4x4.CreateLookAt(eye, _target, Vector3.UnitY);
            var centerDepth = -Vector3.Transform(_boundsCenter, view).Z;
            var near = MathF.Max(_boundsRadius * 0.001f, centerDepth - _boundsRadius * 1.25f);
            var far = MathF.Max(near + _boundsRadius, centerDepth + _boundsRadius * 4);
            var projection = CreateProjection((float)width / height, near, far);
            gl.UseProgram(_program);
            api.SetMatrix(_viewLocation, view);
            api.SetMatrix(_projectionLocation, projection);
            api.Uniform3f(_eyeLocation, eye.X, eye.Y, eye.Z);
            gl.ActiveTexture(Gl.Texture0);

            if (ShowGrid && _grid is not null)
            {
                api.SetMatrix(_modelLocation, _gridModel);
                api.SetMatrix(_normalLocation, Matrix4x4.Identity);
                gl.Uniform1i(_texturedLocation, 0);
                gl.Uniform1i(_normalPackedLayoutLocation, 0);
                gl.Uniform1i(_metalRoughAoTexturedLocation, 0);
                gl.Uniform1i(_colorAlphaMetalLocation, 0);
                gl.Uniform1i(_alphaPassLocation, 0);
                gl.Uniform1i(_opaqueOverrideLocation, 0);
                gl.Uniform1i(_unlitLocation, 1);
                gl.Uniform1i(_matcapTexturedLocation, 0);
                gl.Uniform1i(_pluginShaderLocation, 0);
                api.Uniform3f(_colorLocation, 0.25f, 0.28f, 0.32f);
                DrawGeometry(gl, _grid, false, Gl.Lines);
            }

            api.SetMatrix(_modelLocation, _model);
            api.SetMatrix(_normalLocation, _normal);
            api.Uniform3f(_colorLocation, 0.72f, 0.75f, 0.8f);
            // 不透明/受光照分趟：Emissive 材质只进加色趟，Translucent 材质只进混合趟，
            // 避免它们在不透明趟里以全强度写入颜色和深度（玻璃/发光件会因此挡住内部结构）。
            foreach (var mesh in _meshes.Where(IsBasePass))
                DrawMesh(gl, mesh, 1);

            if (UseTextures)
            {
                var blended = _meshes.Where(IsBlended)
                    .OrderBy(mesh => Vector3.Transform(mesh.Center, view).Z)
                    .ToList();
                if (blended.Count > 0)
                {
                    gl.Enable(Gl.Blend);
                    api.BlendFuncSeparate(Gl.SrcAlpha, Gl.OneMinusSrcAlpha, Gl.One, Gl.OneMinusSrcAlpha);
                    gl.DepthMask(0);
                    foreach (var mesh in blended)
                        DrawMesh(gl, mesh, 2);
                }

                // 发光材质用加色混合近似游戏的 additive pass：黑色纹素贡献为零，
                // 与绘制次序无关，因此不排序。
                var emissive = _meshes.Where(IsEmissive).ToList();
                if (emissive.Count > 0)
                {
                    gl.Enable(Gl.Blend);
                    api.BlendFuncSeparate(Gl.One, Gl.One, Gl.One, Gl.One);
                    gl.DepthMask(0);
                    foreach (var mesh in emissive)
                        DrawMesh(gl, mesh, 3);
                }
            }

            if (ShowBones && _boneOverlays.Count > 0)
            {
                // 骨骼是检查挂接/定位点用的覆盖层：关闭深度测试，被网格遮住的内部骨骼也全部可见。
                gl.Disable(Gl.DepthTest);
                gl.Disable(Gl.Blend);
                gl.Uniform1i(_texturedLocation, 0);
                gl.Uniform1i(_emissiveTexturedLocation, 0);
                gl.Uniform1i(_normalPackedLayoutLocation, 0);
                gl.Uniform1i(_metalRoughAoTexturedLocation, 0);
                gl.Uniform1i(_colorAlphaMetalLocation, 0);
                gl.Uniform1i(_alphaPassLocation, 0);
                gl.Uniform1i(_opaqueOverrideLocation, 0);
                gl.Uniform1i(_unlitLocation, 1);
                gl.Uniform1i(_matcapTexturedLocation, 0);
                gl.Uniform1i(_pluginShaderLocation, 0);
                foreach (var overlay in _boneOverlays)
                {
                    var color = BoneColors[overlay.ColorSlot];
                    api.Uniform3f(_colorLocation, color.X, color.Y, color.Z);
                    DrawGeometry(gl, overlay.Geometry, false, Gl.Lines);
                }
                EnsureBoneMarker(gl);
                if (_boneMarker is not null)
                {
                    api.Uniform3f(_colorLocation, 1.0f, 0.2f, 0.2f);
                    DrawGeometry(gl, _boneMarker, false, Gl.Lines);
                }
                gl.Enable(Gl.DepthTest);
            }
            api.ThrowIfError();
        }
        catch (Exception ex)
        {
            _failed = true;
            if (attachedDepth)
            {
                gl.FramebufferRenderbuffer(Gl.Framebuffer, Gl.DepthAttachment, Gl.Renderbuffer, 0);
                attachedDepth = false;
            }
            DeleteGpuResources(gl);
            ReportFailure(ex);
        }
        finally
        {
            if (attachedDepth)
                gl.FramebufferRenderbuffer(Gl.Framebuffer, Gl.DepthAttachment, Gl.Renderbuffer, 0);
            state?.Restore(gl, api);
        }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        try
        {
            DeleteGpuResources(gl);
        }
        catch (Exception ex)
        {
            ReportFailure(ex);
        }
        finally
        {
            ForgetGpuResources();
            _sceneDirty = true;
        }
    }

    protected override void OnOpenGlLost()
    {
        // 丢失的上下文不能再调用 GL；下次 Init 从 CPU scene 重建。
        ForgetGpuResources();
        _sceneDirty = true;
        _failed = false;
        base.OnOpenGlLost();
        Dispatcher.UIThread.Post(RequestNextFrameRendering);
    }

    private void ReportFailure(Exception exception) =>
        Dispatcher.UIThread.Post(() => RenderFailed?.Invoke(exception.Message));

    private void CreateProgram(GlInterface gl, GlApi api, string? pluginSource)
    {
        var header = GlVersion.Type == GlProfileType.OpenGLES
            ? "#version 300 es\nprecision highp float;\nprecision highp int;\n"
            : "#version 130\n";
        var vertex = 0;
        var fragment = 0;
        try
        {
            vertex = gl.CreateShader(Gl.VertexShader);
            fragment = gl.CreateShader(Gl.FragmentShader);
            if (vertex == 0 || fragment == 0)
                throw new InvalidOperationException(nameof(gl.CreateShader));
            var error = gl.CompileShaderAndGetError(vertex, header + VertexShader);
            if (error is not null)
                throw new InvalidOperationException(error);
            error = gl.CompileShaderAndGetError(fragment, header + BuildFragmentShader(pluginSource));
            if (error is not null)
                throw new InvalidOperationException(error);
            _program = gl.CreateProgram();
            if (_program == 0)
                throw new InvalidOperationException(nameof(gl.CreateProgram));
            gl.AttachShader(_program, vertex);
            gl.AttachShader(_program, fragment);
            gl.BindAttribLocationString(_program, 0, "aPosition");
            gl.BindAttribLocationString(_program, 1, "aNormal");
            gl.BindAttribLocationString(_program, 2, "aUv");
            error = gl.LinkProgramAndGetError(_program);
            if (error is not null)
                throw new InvalidOperationException(error);
            _modelLocation = gl.GetUniformLocationString(_program, "uModel");
            _viewLocation = gl.GetUniformLocationString(_program, "uView");
            _projectionLocation = gl.GetUniformLocationString(_program, "uProjection");
            _normalLocation = gl.GetUniformLocationString(_program, "uNormal");
            _texturedLocation = gl.GetUniformLocationString(_program, "uTextured");
            _alphaPassLocation = gl.GetUniformLocationString(_program, "uAlphaPass");
            _opaqueOverrideLocation = gl.GetUniformLocationString(_program, "uOpaqueOverride");
            _unlitLocation = gl.GetUniformLocationString(_program, "uUnlit");
            _emissiveTexturedLocation = gl.GetUniformLocationString(_program, "uEmissiveTextured");
            _normalPackedLayoutLocation = gl.GetUniformLocationString(_program, "uNormalPackedLayout");
            _metalRoughAoTexturedLocation = gl.GetUniformLocationString(_program, "uMetalRoughAoTextured");
            _colorAlphaMetalLocation = gl.GetUniformLocationString(_program, "uColorAlphaMetal");
            _matcapTexturedLocation = gl.GetUniformLocationString(_program, "uMatcapTextured");
            _pluginShaderLocation = gl.GetUniformLocationString(_program, "uPluginShader");
            for (var index = 0; index < _pluginTextureLocations.Length; index++)
                _pluginTextureLocations[index] = gl.GetUniformLocationString(_program, $"uPluginTex{index}");
            _eyeLocation = gl.GetUniformLocationString(_program, "uEye");
            _colorLocation = gl.GetUniformLocationString(_program, "uColor");
            gl.UseProgram(_program);
            gl.Uniform1i(gl.GetUniformLocationString(_program, "uTexture"), 0);
            gl.Uniform1i(gl.GetUniformLocationString(_program, "uEmissive"), 1);
            gl.Uniform1i(gl.GetUniformLocationString(_program, "uNormalAoRough"), 2);
            gl.Uniform1i(gl.GetUniformLocationString(_program, "uMetalRoughAo"), 3);
            gl.Uniform1i(gl.GetUniformLocationString(_program, "uMatcap"), 4);
            gl.Uniform1i(_pluginShaderLocation, 0);
            for (var index = 0; index < _pluginTextureLocations.Length; index++)
                gl.Uniform1i(_pluginTextureLocations[index], 5 + index);
            api.ThrowIfError();
        }
        finally
        {
            if (vertex != 0) gl.DeleteShader(vertex);
            if (fragment != 0) gl.DeleteShader(fragment);
        }
    }

    /// <summary>
    /// 按当前场景的插件材质着色器源码拼装片元着色器：源码在全局作用域定义固定签名的入口函数
    /// <c>hd2PluginMaterial</c>（契约见 docs/features/PLUGIN_DEVELOPMENT.md），宿主只在
    /// <c>uPluginShader != 0</c> 时调用它；没有插件源码时不插入任何内容。
    /// </summary>
    private static string BuildFragmentShader(string? pluginSource)
    {
        const string definitionsMarker = "//__PLUGIN_DEFINITIONS__";
        const string callMarker = "//__PLUGIN_CALL__";
        var source = string.IsNullOrWhiteSpace(pluginSource) ? null : pluginSource;
        var definitions = source is null ? string.Empty : "\n" + source + "\n";
        var call = source is null
            ? "// uPluginShader is always 0 without plugin shader source."
            : "hd2PluginMaterial(vUv, vPosition, normal, pluginColor, pluginEmissive, pluginNormal, " +
              "pluginRoughness, pluginMetallic, pluginOcclusion, pluginSurfaceAlpha, pluginHasShadingParams);";
        return FragmentShader.Replace(definitionsMarker, definitions).Replace(callMarker, call);
    }

    /// <summary>
    /// 按当前场景的插件着色器源码创建或复用 GL 程序。插件源码编译失败时回退到内置预览着色器，
    /// 并记住源码避免每帧重试；错误交给界面提示，但不阻断模型预览。
    /// </summary>
    private void EnsureProgram(GlInterface gl, GlApi api, ModelPreviewScene scene)
    {
        var pluginSource = scene.MaterialShader is { IsEmpty: false, HasShader: true } shader ? shader.Source : null;
        if (_program != 0 && string.Equals(_programPluginSource, pluginSource, StringComparison.Ordinal))
            return;
        if (_program != 0)
        {
            gl.DeleteProgram(_program);
            _program = 0;
        }
        if (pluginSource is null)
        {
            CreateProgram(gl, api, null);
            _programPluginSource = null;
            _pluginShaderCompiled = false;
            return;
        }
        try
        {
            CreateProgram(gl, api, pluginSource);
            _programPluginSource = pluginSource;
            _pluginShaderCompiled = true;
        }
        catch (Exception error)
        {
            if (_program != 0)
            {
                gl.DeleteProgram(_program);
                _program = 0;
            }
            _pluginShaderCompiled = false;
            _programPluginSource = pluginSource;
            CreateProgram(gl, api, null);
            ReportFailure(new InvalidOperationException("插件预览着色器编译失败，已回退内置预览着色器：" + error.Message, error));
        }
    }

    private void UploadScene(GlInterface gl, GlApi api, ModelPreviewScene scene)
    {
        if (!ReferenceEquals(_uploadedTextures, scene.Textures) || _model != scene.PresentationTransform)
            DeleteSceneResources(gl);
        _uploadedTextures = scene.Textures;
        _meshes.Clear();
        _model = scene.PresentationTransform;
        if (!IsFinite(_model) || !Matrix4x4.Invert(_model, out var inverse))
            throw new InvalidDataException(nameof(scene.PresentationTransform));
        _normal = Matrix4x4.Transpose(inverse);
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        var maxTextureSize = api.GetInteger(Gl.MaxTextureSize);

        foreach (var source in scene.Meshes)
        {
            if (source.Positions.Length == 0 || source.TriangleIndices.Length == 0)
                continue;
            if (!_meshCache.TryGetValue(source, out var mesh))
            {
                var vertices = PrepareVertices(source, out var hasUv);
                var meshMin = new Vector3(float.PositiveInfinity);
                var meshMax = new Vector3(float.NegativeInfinity);
                // 未引用顶点不应撑大相机适配范围。
                foreach (var index in source.TriangleIndices)
                {
                    var point = Vector3.Transform(ReadVector(source.Positions, index), _model);
                    if (!IsFinite(point)) throw new InvalidDataException(nameof(source.Positions));
                    meshMin = Vector3.Min(meshMin, point);
                    meshMax = Vector3.Max(meshMax, point);
                }
                mesh = UploadGeometry(gl, vertices, source.TriangleIndices, true);
                _meshCache.Add(source, mesh);
                mesh.BoundsMin = meshMin;
                mesh.BoundsMax = meshMax;
                mesh.Center = meshMin * 0.5f + meshMax * 0.5f;
                mesh.RenderClass = source.RenderClass;
                if (hasUv)
                {
                    mesh.Texture = source.ColorTextureId is { } colorTextureId
                        ? ResolveTexture(gl, api, scene, colorTextureId, maxTextureSize)
                        : null;
                    mesh.EmissiveTexture = source.MaterialTextures
                        .Get(ModelPreviewTextureRole.Emissive)
                        .Select(textureId => ResolveTexture(gl, api, scene, textureId, maxTextureSize))
                        .FirstOrDefault(static texture => texture is not null);
                    // 两种打包法线布局共用一个采样器：先按 Nar（B 遮蔽、A 粗糙度），
                    // 再按玻璃（B 粗糙度、A 不透明度）；前者是护甲主模板，优先。
                    mesh.PackedNormalTexture = source.MaterialTextures
                        .Get(ModelPreviewTextureRole.NormalOcclusionRoughness)
                        .Select(textureId => ResolveTexture(gl, api, scene, textureId, maxTextureSize))
                        .FirstOrDefault(static texture => texture is not null);
                    if (mesh.PackedNormalTexture is not null)
                        mesh.PackedNormalLayout = PackedLayoutNormalAoRough;
                    else
                    {
                        mesh.PackedNormalTexture = source.MaterialTextures
                            .Get(ModelPreviewTextureRole.NormalRoughnessOpacity)
                            .Select(textureId => ResolveTexture(gl, api, scene, textureId, maxTextureSize))
                            .FirstOrDefault(static texture => texture is not null);
                        if (mesh.PackedNormalTexture is not null)
                            mesh.PackedNormalLayout = PackedLayoutNormalRoughOpacity;
                    }
                    mesh.MetallicRoughnessOcclusionTexture = source.MaterialTextures
                        .Get(ModelPreviewTextureRole.MetallicRoughnessOcclusion)
                        .Select(textureId => ResolveTexture(gl, api, scene, textureId, maxTextureSize))
                        .FirstOrDefault(static texture => texture is not null);
                    mesh.ColorAlphaIsMetallic = source.MaterialTextures.ColorAlphaIsMetallic;
                    // 球面 MatCap 高光（合并通道着色器前置的自定义语义）：只在网格有 UV 时解析，
                    // 与颜色/PBR 贴图独立；没有它的材质完全不受影响。
                    mesh.MatcapTexture = source.MaterialTextures
                        .Get(ModelPreviewTextureRole.MatCap)
                        .Select(textureId => ResolveTexture(gl, api, scene, textureId, maxTextureSize))
                        .FirstOrDefault(static texture => texture is not null);
                    // 插件材质着色器绑定：按网格的材质 Id 取插件声明的贴图列表，依次绑定到
                    // uPluginTex0..3（纹理单元 5..8）。任一贴图解析失败就对本网格关闭插件着色器，
                    // 回退内置预览着色器，避免采样到空纹理。
                    if (scene.MaterialShader is { IsEmpty: false } materialShader &&
                        source.MaterialId is { } materialId)
                    {
                        var pluginTextureIds = materialShader.GetTextures(materialId);
                        if (pluginTextureIds.Count > 0)
                        {
                            var resolvedAll = true;
                            for (var index = 0;
                                 index < pluginTextureIds.Count && index < mesh.PluginTextures.Length;
                                 index++)
                            {
                                var texture = ResolveTexture(gl, api, scene, pluginTextureIds[index], maxTextureSize);
                                if (texture is null)
                                {
                                    resolvedAll = false;
                                    break;
                                }
                                mesh.PluginTextures[index] = texture;
                            }
                            mesh.PluginShader = resolvedAll;
                        }
                    }
                }
            }
            _meshes.Add(mesh);
            min = Vector3.Min(min, mesh.BoundsMin);
            max = Vector3.Max(max, mesh.BoundsMax);
        }

        if (_meshes.Count == 0)
            return;
        var center = min * 0.5f + max * 0.5f;
        var radius = MathF.Max((max * 0.5f - min * 0.5f).Length(), 0.001f);
        if (!IsFinite(center) || !float.IsFinite(radius))
            throw new InvalidDataException(nameof(scene.Meshes));
        var boundsChanged = Vector3.Distance(center, _boundsCenter) > radius * 0.001f ||
                            MathF.Abs(radius - _boundsRadius) > radius * 0.001f;
        _boundsCenter = center;
        _boundsRadius = radius;
        _groundY = min.Y - radius * 0.005f;
        _gridModel = Matrix4x4.CreateScale(radius * 1.5f) *
                     Matrix4x4.CreateTranslation(center.X, _groundY, center.Z);
        if (_grid is null) UploadGrid(gl);
        api.ThrowIfError();
        if (!_cameraFitted || boundsChanged || _resetPending)
            FitCamera();
        _cameraFitted = true;
        _resetPending = false;
        RebuildBoneOverlays(gl, scene);
        if (scene.Textures.Count > 0)
        {
            _pixelsReleased = true;
            _reloadRequested = false;
            TexturesUploaded?.Invoke(scene.Textures);
        }
    }

    private static float[] PrepareVertices(ModelPreviewMesh mesh, out bool hasUv)
    {
        var positions = mesh.Positions;
        var indices = mesh.TriangleIndices;
        if (positions.Length % 3 != 0 || indices.Length % 3 != 0)
            throw new InvalidDataException(nameof(mesh.TriangleIndices));
        var count = positions.Length / 3;
        foreach (var index in indices)
            if ((uint)index >= (uint)count)
                throw new InvalidDataException(nameof(mesh.TriangleIndices));
        var normals = mesh.Normals;
        var generated = normals is null || normals.Length != positions.Length;
        if (generated)
        {
            normals = new float[positions.Length];
            for (var i = 0; i < indices.Length; i += 3)
            {
                var a = ReadVector(positions, indices[i]);
                var b = ReadVector(positions, indices[i + 1]);
                var c = ReadVector(positions, indices[i + 2]);
                var normal = Vector3.Cross(b - a, c - a);
                for (var j = 0; j < 3; j++)
                {
                    var offset = indices[i + j] * 3;
                    normals[offset] += normal.X;
                    normals[offset + 1] += normal.Y;
                    normals[offset + 2] += normal.Z;
                }
            }
        }
        hasUv = mesh.TextureCoordinates is { } uv && uv.Length == checked(count * 2);
        var data = new float[checked(count * 8)];
        for (var i = 0; i < count; i++)
        {
            var position = ReadVector(positions, i);
            if (!IsFinite(position))
                throw new InvalidDataException(nameof(mesh.Positions));
            var normal = ReadVector(normals!, i);
            var length = normal.Length();
            normal = IsFinite(normal) && float.IsFinite(length) && length > 1e-12f
                ? normal / length : Vector3.UnitY;
            var offset = i * 8;
            data[offset] = position.X;
            data[offset + 1] = position.Y;
            data[offset + 2] = position.Z;
            data[offset + 3] = normal.X;
            data[offset + 4] = normal.Y;
            data[offset + 5] = normal.Z;
            if (hasUv)
            {
                var u = mesh.TextureCoordinates![i * 2];
                var v = mesh.TextureCoordinates[i * 2 + 1];
                if (!float.IsFinite(u) || !float.IsFinite(v))
                    throw new InvalidDataException(nameof(mesh.TextureCoordinates));
                data[offset + 6] = u;
                data[offset + 7] = v;
            }
        }
        return data;
    }

    private static GpuMesh UploadGeometry(GlInterface gl, float[] vertices, int[] indices, bool edges)
    {
        var mesh = new GpuMesh { IndexCount = indices.Length };
        try
        {
            mesh.VertexArray = gl.GenVertexArray();
            mesh.VertexBuffer = gl.GenBuffer();
            mesh.IndexBuffer = gl.GenBuffer();
            if (mesh.VertexArray == 0 || mesh.VertexBuffer == 0 || mesh.IndexBuffer == 0)
                throw new InvalidOperationException(nameof(UploadGeometry));
            gl.BindVertexArray(mesh.VertexArray);
            UploadBuffer(gl, Gl.ArrayBuffer, mesh.VertexBuffer, vertices, sizeof(float));
            UploadBuffer(gl, Gl.ElementArrayBuffer, mesh.IndexBuffer, indices, sizeof(int));
            gl.VertexAttribPointer(0, 3, Gl.Float, 0, 8 * sizeof(float), 0);
            gl.VertexAttribPointer(1, 3, Gl.Float, 0, 8 * sizeof(float), 3 * sizeof(float));
            gl.VertexAttribPointer(2, 2, Gl.Float, 0, 8 * sizeof(float), 6 * sizeof(float));
            gl.EnableVertexAttribArray(0);
            gl.EnableVertexAttribArray(1);
            gl.EnableVertexAttribArray(2);
            if (edges)
            {
                var lines = new int[checked(indices.Length * 2)];
                for (var i = 0; i < indices.Length; i += 3)
                {
                    var offset = i * 2;
                    lines[offset] = indices[i];
                    lines[offset + 1] = indices[i + 1];
                    lines[offset + 2] = indices[i + 1];
                    lines[offset + 3] = indices[i + 2];
                    lines[offset + 4] = indices[i + 2];
                    lines[offset + 5] = indices[i];
                }
                mesh.EdgeBuffer = gl.GenBuffer();
                if (mesh.EdgeBuffer == 0)
                    throw new InvalidOperationException(nameof(UploadGeometry));
                mesh.EdgeCount = lines.Length;
                UploadBuffer(gl, Gl.ElementArrayBuffer, mesh.EdgeBuffer, lines, sizeof(int));
            }
            return mesh;
        }
        catch
        {
            DeleteGeometry(gl, mesh);
            throw;
        }
    }

    private static void UploadBuffer(GlInterface gl, int target, int buffer, Array data, int elementSize)
    {
        gl.BindBuffer(target, buffer);
        WithPinned(data, pointer => gl.BufferData(target, checked((nint)data.Length * elementSize), pointer, Gl.StaticDraw));
    }

    /// <summary>按 ID 解析并上传场景贴图，超限或缺失时返回 null（跳过比整场失败更安全）。</summary>
    private GpuTexture? ResolveTexture(GlInterface gl, GlApi api, ModelPreviewScene scene, ulong textureId, int maxTextureSize)
    {
        // 先查已上传的 GPU 贴图：CPU 像素在上传后已释放，隐藏网格重新显示时仍要能命中缓存。
        if (_textures.TryGetValue(textureId, out var cachedTexture))
            return cachedTexture;
        if (!scene.Textures.TryGetValue(textureId, out var texture))
            return null;
        // 一次性捕获像素引用：UI 线程可能在上传期间释放 CPU 像素，捕获后数组仍保持存活。
        var bgra = texture.BgraPixels;
        if (bgra is null)
        {
            RequestTextureReloadOnce();
            return null;
        }
        // 原始分辨率可能超过 GPU 上限，跳过该贴图比让整场渲染失败更安全。
        if (texture.Width > maxTextureSize || texture.Height > maxTextureSize)
        {
            System.Diagnostics.Trace.TraceWarning("Texture {0:x16} {1}x{2} exceeds max texture size {3}; skipped.",
                textureId, texture.Width, texture.Height, maxTextureSize);
            return null;
        }
        var gpuTexture = UploadTexture(gl, api, texture, bgra, maxTextureSize);
        _textures.Add(textureId, gpuTexture);
        return gpuTexture;
    }

    private void RequestTextureReloadOnce()
    {
        if (_reloadRequested) return;
        _reloadRequested = true;
        try
        {
            Dispatcher.UIThread.Post(() => TextureReloadRequired?.Invoke());
        }
        catch (InvalidOperationException)
        {
            // 应用正在关闭，不再需要重新加载
        }
    }

    private static GpuTexture UploadTexture(GlInterface gl, GlApi api, TexturePreviewData texture,
        byte[] bgra, int maxSize)
    {
        if (texture.Width <= 0 || texture.Height <= 0 || texture.Width > maxSize || texture.Height > maxSize)
            throw new InvalidDataException(nameof(texture.Width));
        var rowBytes = checked(texture.Width * 4);
        var length = checked(rowBytes * texture.Height);
        if (bgra.Length < length)
            throw new InvalidDataException(nameof(texture.BgraPixels));
        var hasAlpha = false;
        for (var i = 3; i < length; i += 4)
        {
            if (bgra[i] == byte.MaxValue) continue;
            hasAlpha = true;
            break;
        }
        var id = gl.GenTexture();
        if (id == 0)
            throw new InvalidOperationException(nameof(gl.GenTexture));
        try
        {
            gl.ActiveTexture(Gl.Texture0);
            gl.BindTexture(Gl.Texture2D, id);
            gl.BindBuffer(Gl.PixelUnpackBuffer, 0);
            api.PixelStorei(Gl.UnpackAlignment, 1);
            api.PixelStorei(Gl.UnpackRowLength, 0);
            api.PixelStorei(Gl.UnpackSkipRows, 0);
            api.PixelStorei(Gl.UnpackSkipPixels, 0);
            gl.TexParameteri(Gl.Texture2D, Gl.TextureMinFilter, Gl.LinearMipmapLinear);
            gl.TexParameteri(Gl.Texture2D, Gl.TextureMagFilter, Gl.Linear);
            gl.TexParameteri(Gl.Texture2D, Gl.TextureWrapS, Gl.Repeat);
            gl.TexParameteri(Gl.Texture2D, Gl.TextureWrapT, Gl.Repeat);
            // 先分配存储，再按 4MB 分块做 BGRA→RGBA 上传。原版分辨率的贴图动辄数百 MB，
            // 整张复制一份 RGBA 会让 UI 进程瞬间多占一倍内存。
            if (api.TexSubImage2D is { } texSubImage2D)
            {
                gl.TexImage2D(Gl.Texture2D, 0, Gl.Rgba8, texture.Width, texture.Height, 0,
                    Gl.Rgba, Gl.UnsignedByte, IntPtr.Zero);
                const int ChunkBytes = 4 * 1024 * 1024;
                var chunkRows = Math.Max(1, Math.Min(texture.Height, ChunkBytes / Math.Max(1, rowBytes)));
                var scratch = new byte[rowBytes * chunkRows];
                for (var row = 0; row < texture.Height; row += chunkRows)
                {
                    var rows = Math.Min(chunkRows, texture.Height - row);
                    var rowOffset = row * rowBytes;
                    var byteCount = rows * rowBytes;
                    for (var i = 0; i < byteCount; i += 4)
                    {
                        var source = rowOffset + i;
                        scratch[i] = bgra[source + 2];
                        scratch[i + 1] = bgra[source + 1];
                        scratch[i + 2] = bgra[source];
                        scratch[i + 3] = bgra[source + 3];
                    }
                    WithPinned(scratch, pointer => texSubImage2D(Gl.Texture2D, 0, 0, row,
                        texture.Width, rows, Gl.Rgba, Gl.UnsignedByte, pointer));
                }
            }
            else
            {
                // 极少数不提供 glTexSubImage2D 的实现退回整张转换。
                var rgba = new byte[length];
                for (var i = 0; i < length; i += 4)
                {
                    rgba[i] = bgra[i + 2];
                    rgba[i + 1] = bgra[i + 1];
                    rgba[i + 2] = bgra[i];
                    rgba[i + 3] = bgra[i + 3];
                }
                WithPinned(rgba, pointer => gl.TexImage2D(Gl.Texture2D, 0, Gl.Rgba8, texture.Width,
                    texture.Height, 0, Gl.Rgba, Gl.UnsignedByte, pointer));
            }
            // 预览会把 4096² 贴图缩到几百像素显示，只有 level 0 时高频细节（尤其是刚接入的
            // 法线与粗糙度）会严重走样闪烁；生成完整 mip 链后三线性过滤才读得出这些细节。
            api.GenerateMipmap(Gl.Texture2D);
            api.ThrowIfError();
            return new GpuTexture(id, hasAlpha);
        }
        catch
        {
            gl.DeleteTexture(id);
            throw;
        }
    }

    private void UploadGrid(GlInterface gl)
    {
        const int divisions = 20;
        var vertices = new float[(divisions + 1) * 4 * 8];
        var indices = new int[(divisions + 1) * 4];
        for (var i = 0; i <= divisions; i++)
        {
            var value = -1f + 2f * i / divisions;
            SetGridVertex(i * 4, new Vector3(-1, 0, value));
            SetGridVertex(i * 4 + 1, new Vector3(1, 0, value));
            SetGridVertex(i * 4 + 2, new Vector3(value, 0, -1));
            SetGridVertex(i * 4 + 3, new Vector3(value, 0, 1));
        }
        _grid = UploadGeometry(gl, vertices, indices, false);
        return;

        void SetGridVertex(int index, Vector3 position)
        {
            var offset = index * 8;
            vertices[offset] = position.X;
            vertices[offset + 1] = position.Y;
            vertices[offset + 2] = position.Z;
            vertices[offset + 4] = 1;
            indices[index] = index;
        }
    }

    private bool AttachDepthBuffer(GlInterface gl, GlApi api, int width, int height)
    {
        api.GetFramebufferAttachmentParameteriv(Gl.Framebuffer, Gl.DepthAttachment,
            Gl.FramebufferAttachmentObjectType, out var attachment);
        if (attachment != 0)
            return false;
        if (_depthBuffer == 0)
            _depthBuffer = gl.GenRenderbuffer();
        if (_depthBuffer == 0)
            throw new InvalidOperationException(nameof(gl.GenRenderbuffer));
        gl.BindRenderbuffer(Gl.Renderbuffer, _depthBuffer);
        if (_depthWidth != width || _depthHeight != height)
        {
            gl.RenderbufferStorage(Gl.Renderbuffer, Gl.DepthComponent24, width, height);
            _depthWidth = width;
            _depthHeight = height;
        }
        gl.FramebufferRenderbuffer(Gl.Framebuffer, Gl.DepthAttachment, Gl.Renderbuffer, _depthBuffer);
        return true;
    }

    /// <summary>不透明基趟：发光与半透明材质除外（纹理开关关闭时半透明材质回退到基趟）。</summary>
    private bool IsBasePass(GpuMesh mesh) =>
        !IsEmissive(mesh) && !(UseTextures && mesh.RenderClass == ModelPreviewMaterialRenderClass.Translucent);

    private bool IsEmissive(GpuMesh mesh) =>
        UseTextures && mesh.RenderClass == ModelPreviewMaterialRenderClass.Emissive;

    /// <summary>混合趟：Translucent 材质始终参与（需纹理才有实际观感），带 alpha 通道
    /// 颜色贴图的其余材质沿用旧的软边混合行为。</summary>
    private bool IsBlended(GpuMesh mesh) =>
        (UseTextures && mesh.RenderClass == ModelPreviewMaterialRenderClass.Translucent) ||
        (UseAlpha && UseTextures &&
         mesh.RenderClass != ModelPreviewMaterialRenderClass.Emissive &&
         mesh.Texture is { HasAlpha: true });

    private void DrawMesh(GlInterface gl, GpuMesh mesh, int alphaPass)
    {
        var textured = UseTextures && mesh.Texture is not null;
        gl.ActiveTexture(Gl.Texture0);
        gl.BindTexture(Gl.Texture2D, textured ? mesh.Texture!.Id : 0);
        gl.Uniform1i(_texturedLocation, textured ? 1 : 0);
        // 自发光贴图对所有渲染类别生效：护甲的局部发光件与纯发光材质共用同一条叠加路径。
        var emissiveTextured = UseTextures && mesh.EmissiveTexture is not null;
        gl.ActiveTexture(Gl.Texture1);
        gl.BindTexture(Gl.Texture2D, emissiveTextured ? mesh.EmissiveTexture!.Id : 0);
        gl.Uniform1i(_emissiveTexturedLocation, emissiveTextured ? 1 : 0);
        // 打包数据贴图只在有 UV 的网格上被解析出来，所以非空即意味着可采样。
        var packedLayout = UseTextures ? mesh.PackedNormalLayout : 0;
        gl.ActiveTexture(Gl.Texture2);
        gl.BindTexture(Gl.Texture2D, packedLayout != 0 ? mesh.PackedNormalTexture!.Id : 0);
        gl.Uniform1i(_normalPackedLayoutLocation, packedLayout);
        var metalRoughAo = UseTextures && mesh.MetallicRoughnessOcclusionTexture is not null;
        gl.ActiveTexture(Gl.Texture3);
        gl.BindTexture(Gl.Texture2D, metalRoughAo ? mesh.MetallicRoughnessOcclusionTexture!.Id : 0);
        gl.Uniform1i(_metalRoughAoTexturedLocation, metalRoughAo ? 1 : 0);
        var matcap = UseTextures && mesh.MatcapTexture is not null;
        gl.ActiveTexture(Gl.Texture4);
        gl.BindTexture(Gl.Texture2D, matcap ? mesh.MatcapTexture!.Id : 0);
        gl.Uniform1i(_matcapTexturedLocation, matcap ? 1 : 0);
        // 插件材质着色器：关闭贴图显示或插件源码未编译成功时退回内置着色器。
        var pluginShader = UseTextures && _pluginShaderCompiled && mesh.PluginShader;
        gl.Uniform1i(_pluginShaderLocation, pluginShader ? 1 : 0);
        for (var index = 0; index < mesh.PluginTextures.Length; index++)
        {
            gl.ActiveTexture(Gl.Texture5 + index);
            gl.BindTexture(Gl.Texture2D, pluginShader ? mesh.PluginTextures[index]?.Id ?? 0 : 0);
        }
        // 金属度优先取专用打包图；没有时才退到颜色贴图的 Alpha（需确有颜色贴图）。
        var colorAlphaMetal = textured && !metalRoughAo && mesh.ColorAlphaIsMetallic;
        gl.Uniform1i(_colorAlphaMetalLocation, colorAlphaMetal ? 1 : 0);
        gl.Uniform1i(_alphaPassLocation, alphaPass);
        // 不透明基趟 + "使用贴图透明度"关闭 + 带 alpha 的颜色贴图：半透明像素按
        // 不透明渲染（开关的语义就是忽略贴图透明度），而不是被 alpha 剔除挖成洞。
        gl.Uniform1i(_opaqueOverrideLocation,
            alphaPass == 1 && UseTextures && !UseAlpha && mesh.Texture is { HasAlpha: true } ? 1 : 0);
        // 透明件现在参与光照：拿到打包法线与粗糙度后，无光照的平色玻璃会显得像贴纸。
        // 发光面（加色趟）与瞄准镜等 HUD 面仍按无光照渲染。
        var lit = mesh.RenderClass is ModelPreviewMaterialRenderClass.Opaque
            or ModelPreviewMaterialRenderClass.Translucent;
        gl.Uniform1i(_unlitLocation, Wireframe || !lit ? 1 : 0);
        DrawGeometry(gl, mesh, Wireframe, Gl.Triangles);
    }

    private static void DrawGeometry(GlInterface gl, GpuMesh mesh, bool wireframe, int mode)
    {
        gl.BindVertexArray(mesh.VertexArray);
        gl.BindBuffer(Gl.ElementArrayBuffer, wireframe ? mesh.EdgeBuffer : mesh.IndexBuffer);
        gl.DrawElements(wireframe ? Gl.Lines : mode, wireframe ? mesh.EdgeCount : mesh.IndexCount,
            Gl.UnsignedInt, 0);
    }

    private void DeleteSceneResources(GlInterface gl)
    {
        foreach (var mesh in _meshCache.Values)
            DeleteGeometry(gl, mesh);
        _meshCache.Clear();
        _uploadedTextures = null;
        _meshes.Clear();
        DeleteBoneOverlays(gl);
        if (_grid is not null)
            DeleteGeometry(gl, _grid);
        _grid = null;
        foreach (var texture in _textures.Values)
            gl.DeleteTexture(texture.Id);
        _textures.Clear();
    }

    /// <summary>把当前场景里参与渲染的骨架（按名称/状态机身份去重）上传为连线 + 关节十字。</summary>
    private void RebuildBoneOverlays(GlInterface gl, ModelPreviewScene scene)
    {
        DeleteBoneOverlays(gl);
        var skeletons = new List<ModelPreviewSkeleton>();
        var seen = new HashSet<(ulong BonesId, ulong StateMachineId, int BoneCount)>();
        foreach (var mesh in scene.Meshes)
        {
            if (mesh.Skinning?.Skeleton is not { } skeleton || skeleton.Bones.Count == 0) continue;
            if (seen.Add((skeleton.BonesId, skeleton.StateMachineId, skeleton.Bones.Count)))
                skeletons.Add(skeleton);
        }
        if (skeletons.Count == 0) return;

        var cross = MathF.Max(_boundsRadius * 0.012f, 1e-4f);
        for (var skeletonIndex = 0; skeletonIndex < skeletons.Count; skeletonIndex++)
        {
            var bones = skeletons[skeletonIndex].Bones;
            var vertices = new List<float>(bones.Count * 6 * 8);
            var indices = new List<int>(bones.Count * 9);
            var positions = new Vector3[bones.Count];
            for (var i = 0; i < bones.Count; i++)
            {
                var position = bones[i].BindTransform.Translation;
                positions[i] = IsFinite(position) ? position : new Vector3(float.NaN);
            }
            for (var i = 0; i < bones.Count; i++)
            {
                var position = positions[i];
                if (!IsFinite(position)) continue;
                AddLine(vertices, indices, position - new Vector3(cross, 0, 0), position + new Vector3(cross, 0, 0));
                AddLine(vertices, indices, position - new Vector3(0, cross, 0), position + new Vector3(0, cross, 0));
                AddLine(vertices, indices, position - new Vector3(0, 0, cross), position + new Vector3(0, 0, cross));
                var parentIndex = bones[i].ParentIndex;
                if (parentIndex >= 0 && parentIndex < bones.Count && IsFinite(positions[parentIndex]))
                    AddLine(vertices, indices, position, positions[parentIndex]);
            }
            if (indices.Count == 0) continue;
            var geometry = UploadGeometry(gl, vertices.ToArray(), indices.ToArray(), edges: false);
            _boneOverlays.Add(new BoneOverlay(geometry, skeletonIndex % BoneColors.Length));
        }
    }

    private static void AddLine(List<float> vertices, List<int> indices, Vector3 from, Vector3 to)
    {
        var start = vertices.Count / 8;
        AddBoneVertex(vertices, from);
        AddBoneVertex(vertices, to);
        indices.Add(start);
        indices.Add(start + 1);
    }

    private static void AddBoneVertex(List<float> vertices, Vector3 position)
    {
        vertices.Add(position.X); vertices.Add(position.Y); vertices.Add(position.Z);
        vertices.Add(0); vertices.Add(1); vertices.Add(0);
        vertices.Add(0); vertices.Add(0);
    }

    private void DeleteBoneOverlays(GlInterface gl)
    {
        foreach (var overlay in _boneOverlays)
            DeleteGeometry(gl, overlay.Geometry);
        _boneOverlays.Clear();
        if (_boneMarker is not null)
            DeleteGeometry(gl, _boneMarker);
        _boneMarker = null;
        _boneMarkerSource = null;
        _boneMarkerDirty = true;
    }

    private void EnsureBoneMarker(GlInterface gl)
    {
        if (!_boneMarkerDirty && ReferenceEquals(_boneMarkerSource, SelectedBone)) return;
        if (_boneMarker is not null)
            DeleteGeometry(gl, _boneMarker);
        _boneMarker = null;
        _boneMarkerSource = SelectedBone;
        _boneMarkerDirty = false;
        if (SelectedBone is not { } selected || !IsFinite(selected.Position)) return;
        var arm = MathF.Max(_boundsRadius * 0.06f, 1e-4f);
        var center = selected.Position;
        var vertices = new List<float>(6 * 8);
        var indices = new List<int>(6);
        AddLine(vertices, indices, center - new Vector3(arm, 0, 0), center + new Vector3(arm, 0, 0));
        AddLine(vertices, indices, center - new Vector3(0, arm, 0), center + new Vector3(0, arm, 0));
        AddLine(vertices, indices, center - new Vector3(0, 0, arm), center + new Vector3(0, 0, arm));
        _boneMarker = UploadGeometry(gl, vertices.ToArray(), indices.ToArray(), edges: false);
    }

    private sealed record BoneOverlay(GpuMesh Geometry, int ColorSlot);

    private static void DeleteGeometry(GlInterface gl, GpuMesh mesh)
    {
        if (mesh.VertexArray != 0) gl.DeleteVertexArray(mesh.VertexArray);
        if (mesh.VertexBuffer != 0) gl.DeleteBuffer(mesh.VertexBuffer);
        if (mesh.IndexBuffer != 0) gl.DeleteBuffer(mesh.IndexBuffer);
        if (mesh.EdgeBuffer != 0) gl.DeleteBuffer(mesh.EdgeBuffer);
    }

    private void DeleteGpuResources(GlInterface gl)
    {
        DeleteSceneResources(gl);
        if (_program != 0) gl.DeleteProgram(_program);
        if (_depthBuffer != 0) gl.DeleteRenderbuffer(_depthBuffer);
        _program = _depthBuffer = _depthWidth = _depthHeight = 0;
        _programPluginSource = null;
        _pluginShaderCompiled = false;
    }

    private void ForgetGpuResources()
    {
        _meshCache.Clear();
        _uploadedTextures = null;
        _meshes.Clear();
        _boneOverlays.Clear();
        _boneMarker = null;
        _boneMarkerSource = null;
        _boneMarkerDirty = true;
        _textures.Clear();
        _grid = null;
        _program = _depthBuffer = _depthWidth = _depthHeight = 0;
        _programPluginSource = null;
        _pluginShaderCompiled = false;
        _api = null;
    }

    private void FitCamera()
    {
        var aspect = (float)(Math.Max(Bounds.Width, 1) / Math.Max(Bounds.Height, 1));
        var halfAngle = MathF.Min(FieldOfView / 2, MathF.Atan(MathF.Tan(FieldOfView / 2) * aspect));
        _target = _boundsCenter;
        _distance = _boundsRadius * 1.1f / MathF.Sin(MathF.Max(halfAngle, 0.01f));
    }

    private Vector3 OrbitDirection() => new(
        MathF.Cos(_pitch) * MathF.Sin(_yaw), MathF.Sin(_pitch), MathF.Cos(_pitch) * MathF.Cos(_yaw));

    private static Matrix4x4 CreateProjection(float aspect, float near, float far)
    {
        var f = 1 / MathF.Tan(FieldOfView / 2);
        // System.Numerics 的默认透视深度为 0..1；这里直接构造 OpenGL 的 -1..1 投影。
        return new Matrix4x4(f / aspect, 0, 0, 0, 0, f, 0, 0,
            0, 0, (far + near) / (near - far), -1, 0, 0, 2 * far * near / (near - far), 0);
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        var properties = e.GetCurrentPoint(this).Properties;
        if (e.ClickCount == 2 && properties.IsLeftButtonPressed)
        {
            ReleasePointer();
            ResetCamera();
            e.Handled = true;
            return;
        }
        if (_dragPointer is not null ||
            !(properties.IsLeftButtonPressed || properties.IsRightButtonPressed || properties.IsMiddleButtonPressed))
            return;
        _dragPointer = e.Pointer;
        _panning = properties.IsRightButtonPressed || properties.IsMiddleButtonPressed;
        _lastPointerPosition = e.GetPosition(this);
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_dragPointer != e.Pointer)
            return;
        var point = e.GetPosition(this);
        var delta = point - _lastPointerPosition;
        _lastPointerPosition = point;
        if (_panning)
        {
            var direction = OrbitDirection();
            var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, direction));
            var up = Vector3.Cross(direction, right);
            var factor = 2 * _distance * MathF.Tan(FieldOfView / 2) / (float)Math.Max(Bounds.Height, 1);
            _target += (-right * (float)delta.X + up * (float)delta.Y) * factor;
        }
        else
        {
            _yaw = MathF.IEEERemainder(_yaw - (float)delta.X * 0.008f, MathF.Tau);
            _pitch = Math.Clamp(_pitch + (float)delta.Y * 0.008f, -1.5f, 1.5f);
        }
        e.Handled = true;
        RequestNextFrameRendering();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_dragPointer != e.Pointer)
            return;
        ReleasePointer();
        e.Handled = true;
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        _dragPointer = null;
        _panning = false;
        base.OnPointerCaptureLost(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (!double.IsFinite(e.Delta.Y))
            return;
        _distance = Math.Clamp(_distance * MathF.Exp((float)Math.Clamp(-e.Delta.Y * 0.12, -4, 4)),
            _boundsRadius * 0.02f, _boundsRadius * 200);
        e.Handled = true;
        RequestNextFrameRendering();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleasePointer();
        base.OnDetachedFromVisualTree(e);
    }

    private void ReleasePointer()
    {
        var pointer = _dragPointer;
        _dragPointer = null;
        _panning = false;
        pointer?.Capture(null);
    }

    private static Vector3 ReadVector(float[] values, int index) =>
        new(values[index * 3], values[index * 3 + 1], values[index * 3 + 2]);

    private static bool IsFinite(Vector3 value) =>
        float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z);

    private static bool IsFinite(Matrix4x4 value) =>
        IsFinite(new Vector3(value.M11, value.M12, value.M13)) && float.IsFinite(value.M14) &&
        IsFinite(new Vector3(value.M21, value.M22, value.M23)) && float.IsFinite(value.M24) &&
        IsFinite(new Vector3(value.M31, value.M32, value.M33)) && float.IsFinite(value.M34) &&
        IsFinite(new Vector3(value.M41, value.M42, value.M43)) && float.IsFinite(value.M44);

    private static void WithPinned(Array data, Action<nint> action)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try { action(handle.AddrOfPinnedObject()); }
        finally { handle.Free(); }
    }

    private sealed class GpuMesh
    {
        public int VertexArray;
        public int VertexBuffer;
        public int IndexBuffer;
        public int EdgeBuffer;
        public int IndexCount;
        public int EdgeCount;
        public Vector3 Center;
        public Vector3 BoundsMin;
        public Vector3 BoundsMax;
        public GpuTexture? Texture;
        public GpuTexture? EmissiveTexture;

        /// <summary>打包法线数据贴图，通道布局见 PackedNormalLayout。</summary>
        public GpuTexture? PackedNormalTexture;

        /// <summary>0 = 无；1 = Nar 布局（B 遮蔽、A 粗糙度）；2 = 玻璃布局（B 粗糙度、A 不透明度）。</summary>
        public int PackedNormalLayout;

        /// <summary>Mra 类打包数据贴图：R 金属度、G 粗糙度、B 遮蔽。</summary>
        public GpuTexture? MetallicRoughnessOcclusionTexture;

        /// <summary>球面 MatCap 高光图（合并通道着色器前置的自定义语义，按视图空间法线采样）。</summary>
        public GpuTexture? MatcapTexture;

        /// <summary>插件材质着色器：为真时片元着色器调用插件提供的 hd2PluginMaterial。</summary>
        public bool PluginShader;

        /// <summary>插件绑定的贴图，按插件响应顺序对应 uPluginTex0..3（纹理单元 5..8）。</summary>
        public readonly GpuTexture?[] PluginTextures = new GpuTexture?[ModelPreviewMaterialShaderExtension.MaxTexturesPerMaterial];

        /// <summary>颜色贴图的 Alpha 是金属度（BaseColorMetalMap），不是透明度。</summary>
        public bool ColorAlphaIsMetallic;
        public ModelPreviewMaterialRenderClass RenderClass;
    }

    private sealed record GpuTexture(int Id, bool HasAlpha);

    private sealed class GlApi
    {
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void MatrixDelegate(int location, int count, byte transpose, nint values);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void Vector3Delegate(int location, float x, float y, float z);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void IntPairDelegate(int name, int value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void IntDelegate(int value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void FloatDelegate(float value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void BlendDelegate(int sourceRgb, int destRgb, int sourceAlpha, int destAlpha);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void GetValuesDelegate(int name, nint values);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void AttachmentDelegate(int target, int attachment, int name, out int value);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate byte IsEnabledDelegate(int capability);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void ColorMaskDelegate(byte red, byte green, byte blue, byte alpha);
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate int GetErrorDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        public delegate void TexSubImage2DDelegate(int target, int level, int xoffset, int yoffset,
            int width, int height, int format, int type, nint pixels);

        public readonly MatrixDelegate UniformMatrix4fv;
        public readonly Vector3Delegate Uniform3f;
        public readonly IntPairDelegate PixelStorei;
        public readonly IntDelegate GenerateMipmap;
        public readonly IntPairDelegate BlendEquationSeparate;
        public readonly FloatDelegate LineWidth;
        public readonly BlendDelegate BlendFuncSeparate;
        public readonly AttachmentDelegate GetFramebufferAttachmentParameteriv;
        public readonly IsEnabledDelegate IsEnabled;
        public readonly ColorMaskDelegate ColorMask;
        /// <summary>桌面 GL/ANGLE 都提供；缺失时退回整张 RGBA 上传。</summary>
        public readonly TexSubImage2DDelegate? TexSubImage2D;
        private readonly GetValuesDelegate _getIntegerv;
        private readonly GetValuesDelegate _getFloatv;
        private readonly GetErrorDelegate _getError;

        public GlApi(GlInterface gl)
        {
            UniformMatrix4fv = Load<MatrixDelegate>(gl, "glUniformMatrix4fv");
            Uniform3f = Load<Vector3Delegate>(gl, "glUniform3f");
            PixelStorei = Load<IntPairDelegate>(gl, "glPixelStorei");
            GenerateMipmap = Load<IntDelegate>(gl, "glGenerateMipmap");
            BlendEquationSeparate = Load<IntPairDelegate>(gl, "glBlendEquationSeparate");
            LineWidth = Load<FloatDelegate>(gl, "glLineWidth");
            BlendFuncSeparate = Load<BlendDelegate>(gl, "glBlendFuncSeparate");
            GetFramebufferAttachmentParameteriv = Load<AttachmentDelegate>(gl, "glGetFramebufferAttachmentParameteriv");
            IsEnabled = Load<IsEnabledDelegate>(gl, "glIsEnabled");
            ColorMask = Load<ColorMaskDelegate>(gl, "glColorMask");
            var texSubImage2D = gl.GetProcAddress("glTexSubImage2D");
            TexSubImage2D = texSubImage2D == 0 || texSubImage2D == 1 || texSubImage2D == 2 ||
                            texSubImage2D == 3 || texSubImage2D == -1
                ? null
                : Marshal.GetDelegateForFunctionPointer<TexSubImage2DDelegate>(texSubImage2D);
            _getIntegerv = Load<GetValuesDelegate>(gl, "glGetIntegerv");
            _getFloatv = Load<GetValuesDelegate>(gl, "glGetFloatv");
            _getError = Load<GetErrorDelegate>(gl, "glGetError");
        }

        private static T Load<T>(GlInterface gl, string name) where T : Delegate
        {
            var pointer = gl.GetProcAddress(name);
            if (pointer == 0 || pointer == 1 || pointer == 2 || pointer == 3 || pointer == -1)
                throw new NotSupportedException(name);
            return Marshal.GetDelegateForFunctionPointer<T>(pointer);
        }

        public int GetInteger(int name) => GetIntegers(name, 1)[0];

        public int[] GetIntegers(int name, int count)
        {
            var values = new int[count];
            WithPinned(values, pointer => _getIntegerv(name, pointer));
            return values;
        }

        public float[] GetFloats(int name, int count)
        {
            var values = new float[count];
            WithPinned(values, pointer => _getFloatv(name, pointer));
            return values;
        }

        public void SetMatrix(int location, Matrix4x4 value)
        {
            // 行向量矩阵原样传入列主序 GL，等效于转置；GLES 要求 transpose=false。
            float[] values = [value.M11, value.M12, value.M13, value.M14,
                value.M21, value.M22, value.M23, value.M24,
                value.M31, value.M32, value.M33, value.M34,
                value.M41, value.M42, value.M43, value.M44];
            WithPinned(values, pointer => UniformMatrix4fv(location, 1, 0, pointer));
        }

        public void ThrowIfError()
        {
            var error = _getError();
            if (error != 0)
                throw new InvalidOperationException($"GL 0x{error:X4}");
        }
    }

    private sealed class GlState
    {
        private static readonly int[] Capabilities = [Gl.DepthTest, Gl.Blend, Gl.CullFace, Gl.ScissorTest,
            Gl.StencilTest, Gl.RasterizerDiscard, Gl.PolygonOffsetFill];
        private static readonly int[] PixelStoreNames = [Gl.UnpackAlignment, Gl.UnpackRowLength,
            Gl.UnpackSkipRows, Gl.UnpackSkipPixels];
        private readonly bool[] _enabled;
        private readonly int[] _pixelStore;
        private readonly int[] _viewport;
        private readonly int[] _colorMask;
        private readonly float[] _clearColor;
        private readonly float _clearDepth;
        private readonly float _lineWidth;
        private readonly int _drawFramebuffer;
        private readonly int _readFramebuffer;
        private readonly int _program;
        private readonly int _vertexArray;
        private readonly int _arrayBuffer;
        private readonly int _unpackBuffer;
        private readonly int _renderbuffer;
        private readonly int _activeTexture;
        private readonly int _texture;
        private readonly int _depthMask;
        private readonly int _depthFunc;
        private readonly int _sourceRgb;
        private readonly int _destRgb;
        private readonly int _sourceAlpha;
        private readonly int _destAlpha;
        private readonly int _equationRgb;
        private readonly int _equationAlpha;

        public GlState(GlInterface gl, GlApi api)
        {
            _drawFramebuffer = api.GetInteger(0x8CA6);
            _readFramebuffer = api.GetInteger(0x8CAA);
            _program = api.GetInteger(0x8B8D);
            _vertexArray = api.GetInteger(0x85B5);
            _arrayBuffer = api.GetInteger(0x8894);
            _unpackBuffer = api.GetInteger(0x88EF);
            _renderbuffer = api.GetInteger(0x8CA7);
            _activeTexture = api.GetInteger(0x84E0);
            _viewport = api.GetIntegers(0x0BA2, 4);
            _colorMask = api.GetIntegers(0x0C23, 4);
            _clearColor = api.GetFloats(0x0C22, 4);
            _clearDepth = api.GetFloats(0x0B73, 1)[0];
            _lineWidth = api.GetFloats(0x0B21, 1)[0];
            _depthMask = api.GetInteger(0x0B72);
            _depthFunc = api.GetInteger(0x0B74);
            _sourceRgb = api.GetInteger(0x80C9);
            _destRgb = api.GetInteger(0x80C8);
            _sourceAlpha = api.GetInteger(0x80CB);
            _destAlpha = api.GetInteger(0x80CA);
            _equationRgb = api.GetInteger(0x8009);
            _equationAlpha = api.GetInteger(0x883D);
            _enabled = Capabilities.Select(capability => api.IsEnabled(capability) != 0).ToArray();
            _pixelStore = PixelStoreNames.Select(api.GetInteger).ToArray();
            gl.ActiveTexture(Gl.Texture0);
            _texture = api.GetInteger(0x8069);
        }

        public void Restore(GlInterface gl, GlApi api)
        {
            gl.BindVertexArray(_vertexArray);
            gl.BindBuffer(Gl.ArrayBuffer, _arrayBuffer);
            gl.BindBuffer(Gl.PixelUnpackBuffer, _unpackBuffer);
            gl.BindRenderbuffer(Gl.Renderbuffer, _renderbuffer);
            gl.ActiveTexture(Gl.Texture0);
            gl.BindTexture(Gl.Texture2D, _texture);
            gl.ActiveTexture(_activeTexture);
            gl.UseProgram(_program);
            gl.DepthMask(_depthMask);
            gl.DepthFunc(_depthFunc);
            api.ColorMask((byte)_colorMask[0], (byte)_colorMask[1], (byte)_colorMask[2], (byte)_colorMask[3]);
            api.BlendFuncSeparate(_sourceRgb, _destRgb, _sourceAlpha, _destAlpha);
            api.BlendEquationSeparate(_equationRgb, _equationAlpha);
            api.LineWidth(_lineWidth);
            gl.ClearColor(_clearColor[0], _clearColor[1], _clearColor[2], _clearColor[3]);
            gl.ClearDepth(_clearDepth);
            for (var i = 0; i < PixelStoreNames.Length; i++)
                api.PixelStorei(PixelStoreNames[i], _pixelStore[i]);
            for (var i = 0; i < Capabilities.Length; i++)
            {
                if (_enabled[i]) gl.Enable(Capabilities[i]);
                else gl.Disable(Capabilities[i]);
            }
            gl.Viewport(_viewport[0], _viewport[1], _viewport[2], _viewport[3]);
            gl.BindFramebuffer(Gl.DrawFramebuffer, _drawFramebuffer);
            gl.BindFramebuffer(Gl.ReadFramebuffer, _readFramebuffer);
        }
    }

    private static class Gl
    {
        public const int Framebuffer = 0x8D40, Renderbuffer = 0x8D41, FramebufferComplete = 0x8CD5;
        public const int DrawFramebuffer = 0x8CA9, ReadFramebuffer = 0x8CA8, FuncAdd = 0x8006;
        public const int DepthAttachment = 0x8D00, FramebufferAttachmentObjectType = 0x8CD0, DepthComponent24 = 0x81A6;
        public const int ColorBufferBit = 0x4000, DepthBufferBit = 0x0100;
        public const int DepthTest = 0x0B71, Blend = 0x0BE2, CullFace = 0x0B44, ScissorTest = 0x0C11;
        public const int StencilTest = 0x0B90, RasterizerDiscard = 0x8C89, PolygonOffsetFill = 0x8037, Lequal = 0x0203;
        public const int ArrayBuffer = 0x8892, ElementArrayBuffer = 0x8893, PixelUnpackBuffer = 0x88EC, StaticDraw = 0x88E4;
        public const int Float = 0x1406, UnsignedInt = 0x1405, UnsignedByte = 0x1401, Triangles = 4, Lines = 1;
        public const int Texture0 = 0x84C0, Texture1 = 0x84C1, Texture2 = 0x84C2, Texture3 = 0x84C3, Texture4 = 0x84C4, Texture5 = 0x84C5, Texture2D = 0x0DE1, Rgba = 0x1908, Rgba8 = 0x8058, MaxTextureSize = 0x0D33;
        public const int TextureMinFilter = 0x2801, TextureMagFilter = 0x2800, TextureWrapS = 0x2802, TextureWrapT = 0x2803;
        public const int Linear = 0x2601, LinearMipmapLinear = 0x2703, Repeat = 0x2901, UnpackAlignment = 0x0CF5, UnpackRowLength = 0x0CF2;
        public const int UnpackSkipRows = 0x0CF3, UnpackSkipPixels = 0x0CF4;
        public const int VertexShader = 0x8B31, FragmentShader = 0x8B30;
        public const int SrcAlpha = 0x0302, OneMinusSrcAlpha = 0x0303, One = 1;
    }

    private const string VertexShader = """
        in vec3 aPosition;
        in vec3 aNormal;
        in vec2 aUv;
        uniform mat4 uModel;
        uniform mat4 uView;
        uniform mat4 uProjection;
        uniform mat4 uNormal;
        out vec3 vNormal;
        out vec3 vPosition;
        out vec2 vUv;
        void main()
        {
            vNormal = mat3(uNormal) * aNormal;
            vec4 world = uModel * vec4(aPosition, 1.0);
            vPosition = world.xyz;
            vUv = aUv;
            gl_Position = uProjection * uView * world;
        }
        """;

    private const string FragmentShader = """
        in vec3 vNormal;
        in vec3 vPosition;
        in vec2 vUv;
        uniform sampler2D uTexture;
        uniform sampler2D uEmissive;
        uniform sampler2D uNormalAoRough;
        uniform sampler2D uMetalRoughAo;
        // 球面 MatCap（合并通道着色器前置）：按视图空间法线查表，只作高光/边缘光近似。
        uniform sampler2D uMatcap;
        uniform int uMatcapTextured;
        // 插件材质着色器：uPluginShader != 0 时调用插件提供的 hd2PluginMaterial，
        // 插件贴图绑定在纹理单元 5..8；未启用插件或插件源码编译失败时恒为 0。
        uniform sampler2D uPluginTex0;
        uniform sampler2D uPluginTex1;
        uniform sampler2D uPluginTex2;
        uniform sampler2D uPluginTex3;
        uniform int uPluginShader;
        // MatCap 需要在片元里把世界空间法线转到视图空间（法线矩阵不适用于该用途）。
        uniform mat4 uView;
        uniform int uTextured;
        uniform int uEmissiveTextured;
        uniform int uNormalPackedLayout;
        uniform int uMetalRoughAoTextured;
        uniform int uColorAlphaMetal;
        uniform int uAlphaPass;
        uniform int uOpaqueOverride;
        uniform int uUnlit;
        uniform vec3 uColor;
        uniform vec3 uEye;
        out vec4 fragColor;
        // 游戏把颜色贴图基本标成 BC7_UNORM（实测 178 张 BaseColor 里 137 张是 98，只有 27 张
        // 是 _SRGB 的 99），sRGB 解码在着色器里完成，所以预览按材质角色而不是 DXGI 格式判断：
        // 颜色采样转线性，数据采样（法线/遮蔽/粗糙度/金属）保持原值。
        // 用 2.2 幂而非分段精确曲线，与输出编码严格互逆，中间调差异在预览精度内可忽略。
        vec3 toLinear(vec3 value)
        {
            return pow(value, vec3(2.2));
        }
        vec3 toSrgb(vec3 value)
        {
            return pow(max(value, vec3(0.0)), vec3(1.0 / 2.2));
        }
        //__PLUGIN_DEFINITIONS__
        void main()
        {
            vec3 normal = vNormal / max(length(vNormal), 0.00001);
            float occlusion = 1.0;
            float roughness = 0.6;
            float metallic = 0.0;
            vec4 color;
            float colorAlpha;
            float surfaceAlpha;
            vec3 emissive;
            bool hasShadingParams = false;
            if (uPluginShader != 0)
            {
                // 插件材质路径：入口函数填写材质输入（可自行采样 uPluginTex0..3、调用
                // toLinear 并通过 surfaceAlpha 给出不透明度），透明度剔除、光照与输出由宿主统一处理。
                vec4 pluginColor = vec4(1.0);
                vec3 pluginEmissive = vec3(0.0);
                vec3 pluginNormal = normal;
                float pluginRoughness = 0.6;
                float pluginMetallic = 0.0;
                float pluginOcclusion = 1.0;
                float pluginSurfaceAlpha = 1.0;
                bool pluginHasShadingParams = false;
                //__PLUGIN_CALL__
                color = pluginColor;
                colorAlpha = pluginColor.a;
                emissive = pluginEmissive;
                normal = pluginNormal;
                roughness = pluginRoughness;
                metallic = pluginMetallic;
                occlusion = pluginOcclusion;
                surfaceAlpha = pluginSurfaceAlpha;
                hasShadingParams = pluginHasShadingParams;
            }
            else
            {
                color = uTextured != 0 ? texture(uTexture, vUv) : vec4(uColor, 1.0);
                // BaseColorMetalMap 的金属度就在颜色贴图的 Alpha 里，必须在透明度覆盖之前取。
                colorAlpha = color.a;
                emissive = uEmissiveTextured != 0 ? toLinear(texture(uEmissive, vUv).rgb) : vec3(0.0);
                // 打包数据贴图先采样：玻璃布局（2）的 A 就是不透明度，透明度剔除必须用它，
                // 而不是颜色贴图的 Alpha——玻璃材质往往只有这一张贴图。
                vec4 dataSample = vec4(0.0, 0.0, 1.0, 1.0);
                if (uNormalPackedLayout != 0)
                    dataSample = texture(uNormalAoRough, vUv);
                surfaceAlpha = uNormalPackedLayout == 2 ? dataSample.a : colorAlpha;
                // "使用贴图透明度"关闭时带 alpha 的网格仍留在不透明基趟，此时用户语义是
                // "忽略贴图透明度"，半透明像素必须按不透明渲染；否则基趟的 alpha 剔除
                // 会把蕾丝/刺绣等半透明纹素挖成洞，露出底下的其他网格（实测白点噪斑）。
                if (uNormalPackedLayout != 0)
                {
                    if (uNormalPackedLayout == 2)
                    {
                        roughness = dataSample.b;
                    }
                    else
                    {
                        occlusion = dataSample.b;
                        roughness = dataSample.a;
                    }
                    // RG 是切线空间法线的 xy，Z 按单位长度重建；预览顶点流没有导出切线，
                    // 所以 TBN 用位置与 UV 的屏幕导数构造（导数退化时保留原法线）。
                    vec3 dp1 = dFdx(vPosition);
                    vec3 dp2 = dFdy(vPosition);
                    vec2 duv1 = dFdx(vUv);
                    vec2 duv2 = dFdy(vUv);
                    vec3 tangent = dp1 * duv2.y - dp2 * duv1.y;
                    vec3 bitangent = dp2 * duv1.x - dp1 * duv2.x;
                    if (dot(tangent, tangent) > 1e-12 && dot(bitangent, bitangent) > 1e-12)
                    {
                        tangent = tangent - normal * dot(tangent, normal);
                        tangent = normalize(tangent);
                        bitangent = cross(normal, tangent);
                        vec2 xy = dataSample.xy * 2.0 - 1.0;
                        vec3 detail = vec3(xy, sqrt(max(1.0 - dot(xy, xy), 0.0)));
                        normal = normalize(tangent * detail.x + bitangent * detail.y + normal * detail.z);
                    }
                }
                // 金属度有两个来源：专用 Mra 打包图（R 金属、G 粗糙、B 遮蔽）优先，
                // 否则取 BaseColorMetalMap 存在颜色 Alpha 里的金属度。
                hasShadingParams = uNormalPackedLayout != 0;
                if (uMetalRoughAoTextured != 0)
                {
                    vec4 mra = texture(uMetalRoughAo, vUv);
                    metallic = mra.r;
                    roughness = mra.g;
                    occlusion = mra.b;
                    hasShadingParams = true;
                }
                else if (uColorAlphaMetal != 0)
                {
                    metallic = colorAlpha;
                    hasShadingParams = true;
                }
            }
            // 两趟透明度剔除对内置与插件材质同一口径：强制不透明覆盖优先，其次按不透明度分趟。
            if (uOpaqueOverride == 1)
                surfaceAlpha = 1.0;
            if (uAlphaPass == 1 && surfaceAlpha < 0.999) discard;
            if (uAlphaPass == 2 && (surfaceAlpha >= 0.999 || surfaceAlpha <= 0.001)) discard;
            vec3 albedo = toLinear(color.rgb);
            vec3 keyDirection = normalize(vec3(0.4, 0.8, 0.6));
            vec3 fillDirection = normalize(vec3(-0.7, 0.25, -0.4));
            float key = abs(dot(normal, keyDirection));
            float fill = abs(dot(normal, fillDirection));
            // 遮蔽只压环境项，与游戏里 AO 作用于间接光的语义一致。
            float light = uUnlit != 0 ? 1.0 : 0.32 * occlusion + 0.5 * key + 0.18 * fill;
            // 金属面几乎不产生漫反射，颜色改由高光承载（预览近似，不是游戏的 GGX）。
            vec3 result = albedo * (1.0 - 0.95 * metallic) * light;
            if (uUnlit == 0 && uMatcapTextured != 0 && uPluginShader == 0)
            {
                // 合并通道着色近似（动漫风格着色器族）：预览不执行游戏着色器，改用三段平涂
                // 明暗代替连续漫反射，再用视图空间法线采样球面 MatCap 叠加高光/边缘光。
                // 只对材质带 MatCap 贴图输入的网格生效，其余材质保持原有光照。
                float band = 0.55 + 0.25 * smoothstep(0.15, 0.25, key) + 0.20 * smoothstep(0.55, 0.65, key);
                vec3 viewNormal = normalize(mat3(uView) * normal);
                vec2 matcapUv = vec2(viewNormal.x * 0.5 + 0.5, 0.5 - viewNormal.y * 0.5);
                vec3 matcap = toLinear(texture(uMatcap, matcapUv).rgb);
                result = albedo * (1.0 - 0.95 * metallic) * band * mix(0.6, 1.0, occlusion) + matcap * 0.35;
                // 带 MatCap 的材质用平涂明暗 + 球面高光近似，跳过下方连续高光分支。
            }
            // 只有拿到真实粗糙度或金属度的材质才加高光：近似目标是"看得出质感差异"。
            // 插件材质着色器保留宿主 PBR 高光（该网格同时带独立 MatCap 输入时除外）。
            if (uUnlit == 0 && (uPluginShader != 0 || uMatcapTextured == 0) && hasShadingParams)
            {
                vec3 viewDirection = normalize(uEye - vPosition);
                vec3 halfVector = normalize(keyDirection + viewDirection);
                float shape = pow(max(dot(normal, halfVector), 0.0), mix(4.0, 110.0, 1.0 - roughness));
                vec3 specularColor = mix(vec3(0.04), albedo, metallic);
                result += specularColor * shape * mix(0.08, 0.6, metallic) * (1.2 - roughness);
            }
            // 光照在线性空间算完后编码回显示色；无光照材质（light=1）正好一进一出还原原色。
            fragColor = vec4(toSrgb(clamp(result + emissive, vec3(0.0), vec3(1.0))),
                uAlphaPass == 2 ? surfaceAlpha : 1.0);
        }
        """;
}
