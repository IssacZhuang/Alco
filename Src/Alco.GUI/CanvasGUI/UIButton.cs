using System.Numerics;
using System.Runtime.CompilerServices;
using Alco.Graphics;
using Alco.Rendering;

namespace Alco.GUI;

/// <summary>
/// The button UI node.
/// </summary>
public class UIButton : UISelectable
{
    private TransitionMode _transitionMode = TransitionMode.None;
    private SelectableState _selectableState = SelectableState.Normal;

    private UINode? _transitionTarget = null;
    private UIImage? _transitionImageTarget = null;

    /// <summary>
    /// The target of the transition, depends on the TransitionMode.
    /// The target must be a UIImage if TransitionMode is ColorTint or SpriteSwap
    /// </summary>
    /// <value></value>
    public UINode? TransitionTarget
    {
        get
        {
            return _transitionTarget;
        }
        set
        {
            _transitionTarget = value;
            _transitionImageTarget = value as UIImage;
        }
    }
    private float _tTransition = 0;
    private bool _inTransition = false;
    /// <summary>
    /// The duration of the transition
    /// </summary>
    /// <value></value>
    public float FadeDuration { get; set; } = 0.1f;
    //for TransitionMode.ColorTint, use TransitionTarget as the target

    private ColorFloat _colorTweenStart = new ColorFloat(1, 1, 1, 1);
    private ColorFloat _colorTweenEnd = new ColorFloat(1, 1, 1, 1);
    private ColorFloat _colorNormal = new ColorFloat(1, 1, 1, 1);
    private ColorFloat _colorHover = new ColorFloat(1, 1, 1, 1);
    private ColorFloat _colorPressing = new ColorFloat(1, 1, 1, 1);
    private ColorFloat _colorDisabled = new ColorFloat(1, 1, 1, 1);
    private bool _hasColorDisabled = false;


    /// <summary>
    /// The color of the button in normal state
    /// </summary>
    /// <returns></returns>
    public ColorFloat ColorNormal
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _colorNormal;
        set
        {
            _colorNormal = value;
            ReapplyTransitionState();
        }
    }
    /// <summary>
    /// The color of the button in hover state
    /// </summary>
    /// <returns></returns>
    public ColorFloat ColorHover
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _colorHover;
        set
        {
            _colorHover = value;
            ReapplyTransitionState();
        }
    }
    /// <summary>
    /// The color of the button in pressing state
    /// </summary>
    /// <returns></returns>
    public ColorFloat ColorPressing
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _colorPressing;
        set
        {
            _colorPressing = value;
            ReapplyTransitionState();
        }
    }
    /// <summary>
    /// The color of the button in disabled state. Falls back to <see cref="ColorNormal"/> until explicitly assigned.
    /// </summary>
    /// <returns></returns>
    public ColorFloat ColorDisabled
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _hasColorDisabled ? _colorDisabled : _colorNormal;
        set
        {
            _colorDisabled = value;
            _hasColorDisabled = true;
            ReapplyTransitionState();
        }
    }

    //for TransitionMode.Transform, use TransitionTarget not used, transform will be applied to self
    private Transform2D _transformTweenStart = Transform2D.Identity;
    private Transform2D _transformTweenEnd = Transform2D.Identity;


    /// <summary>
    /// The transform of the button in normal state
    /// </summary>
    /// <value></value>
    public Transform2D TransformNormal { get; set; } = Transform2D.Identity;
    /// <summary>
    /// The transform of the button in hover state
    /// </summary>
    /// <value></value>
    public Transform2D TransformHover { get; set; } = Transform2D.Identity;
    /// <summary>
    /// The transform of the button in pressing state
    /// </summary>
    /// <value></value>
    public Transform2D TransformPressing { get; set; } = Transform2D.Identity;
    /// <summary>
    /// The transform of the button in disabled state
    /// </summary>
    /// <value></value>
    public Transform2D TransformDisabled { get; set; } = Transform2D.Identity;

    //for TransitionMode.SpriteSwap, use TransitionTarget as the target

    /// <summary>
    /// The texture of the button in normal state.
    /// </summary>
    public Texture? ImageNormal { get; set; } = null;
    /// <summary>
    /// The texture of the button in hover state.
    /// </summary>
    public Texture? ImageHover { get; set; } = null;
    /// <summary>
    /// The texture of the button in pressing state.
    /// </summary>
    public Texture? ImagePressing { get; set; } = null;
    /// <summary>
    /// The texture of the button in disabled state.
    /// </summary>
    public Texture? ImageDisabled { get; set; } = null;

    //for TransitionMode.NodeSwap, TransitionTarget not used

    /// <summary>
    /// The node shown when the button in normal state
    /// </summary>
    /// <value></value>
    public UINode? NodeNormal { get; set; } = null;
    /// <summary>
    /// The node shown when the button in hover state
    /// </summary>
    /// <value></value>
    public UINode? NodeHover { get; set; } = null;
    /// <summary>
    /// The node shown when the button in pressing state
    /// </summary>
    /// <value></value>
    public UINode? NodePressing { get; set; } = null;
    /// <summary>
    /// The node shown when the button in disabled state
    /// </summary>
    /// <value></value>
    public UINode? NodeDisabled { get; set; } = null;

    /// <summary>
    /// The transition mode of the button
    /// </summary>
    /// <value></value>
    public TransitionMode TransitionMode
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => _transitionMode;
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        set
        {
            _transitionMode = value;
            OnTransitionStateChanged();
        }
    }

    /// <summary>
    /// Initializes a new button node.
    /// </summary>
    public UIButton()
    {
    }


    protected override void OnUpdate(Canvas canvas, float delta)
    {
        base.OnUpdate(canvas, delta);
        SyncInteractableState();

        if (!_inTransition)
        {
            return;
        }

        if (FadeDuration == 0)
        {
            _tTransition = 1;
        }
        else
        {
            _tTransition += delta / FadeDuration;
        }

        float t = math.clamp(_tTransition, 0, 1);
        t = EasingUtility.QuadInOut(t);
        if ((_transitionMode & TransitionMode.ColorTint) != 0)
        {
            UpdateColorTween(t);
        }

        if ((_transitionMode & TransitionMode.Transform) != 0)
        {
            UpdateTransform(t);
        }

        if (_tTransition >= 1)
        {
            _inTransition = false;
        }
    }


    public override void OnHover(Canvas canvas, Vector2 mousePosition)
    {
        base.OnHover(canvas, mousePosition);
        TryChangeTransitionState(SelectableState.Hover);
    }

    /// <inheritdoc/>
    public override void OnUnhover(Canvas canvas, Vector2 mousePosition)
    {
        base.OnUnhover(canvas, mousePosition);
        TryChangeTransitionState(SelectableState.Normal);
    }

    public override void OnPressDown(Canvas canvas, Vector2 mousePosition)
    {
        base.OnPressDown(canvas, mousePosition);
        TryChangeTransitionState(SelectableState.Pressing);
    }

    public override void OnPressUp(Canvas canvas, Vector2 mousePosition)
    {
        base.OnPressUp(canvas, mousePosition);
        TryChangeTransitionState(SelectableState.Normal);
    }

    protected override void OnAttachToTree(Canvas canvas)
    {
        SyncInteractableState();
        ReapplyTransitionState();
    }

    /// <summary>
    /// Gets the current interactive state of this button.
    /// </summary>
    public SelectableState CurrentState => _selectableState;

    /// <summary>
    /// Invoked whenever the button's interactive state changes or is reapplied.
    /// Subclasses can override this to synchronize secondary visual targets such as inverted text colors.
    /// </summary>
    /// <param name="state">The current selectable state.</param>
    protected virtual void OnSelectableStateChanged(SelectableState state)
    {
    }

    private void SyncInteractableState()
    {
        if (!IsInteractable)
        {
            TryChangeTransitionState(SelectableState.Disabled);
        }
        else if (_selectableState == SelectableState.Disabled)
        {
            TryChangeTransitionState(SelectableState.Normal);
        }
    }

    private void TryChangeTransitionState(SelectableState state)
    {
        if (_selectableState != state)
        {
            _selectableState = state;
            OnTransitionStateChanged();
        }
    }

    /// <summary>
    /// Immediately applies the transition visuals (color/transform/sprite/node) for the
    /// current selectable state, skipping the fade tween. Invoked automatically when a
    /// state-dependent property (e.g. <see cref="ColorNormal"/>) changes, keeping the
    /// displayed target in sync outside of an interactive state change.
    /// </summary>
    private void ReapplyTransitionState()
    {
        if (!IsInteractable)
        {
            _selectableState = SelectableState.Disabled;
        }
        else if (_selectableState == SelectableState.Disabled)
        {
            _selectableState = SelectableState.Normal;
        }

        if ((_transitionMode & TransitionMode.ColorTint) != 0 && _transitionTarget != null)
        {
            ColorFloat color = GetColorFromState(_selectableState);
            _colorTweenStart = color;
            _colorTweenEnd = color;
            _transitionTarget.Color = color;
        }

        if ((_transitionMode & TransitionMode.Transform) != 0 && _transitionTarget != null)
        {
            Transform2D transform = GetTransformFromState(_selectableState);
            _transformTweenStart = transform;
            _transformTweenEnd = transform;
            _transitionTarget.LocalTransform = transform;
        }

        if ((_transitionMode & TransitionMode.SpriteSwap) != 0)
        {
            RefreshSpriteSwap();
        }

        if ((_transitionMode & TransitionMode.NodeSwap) != 0)
        {
            RefreshNodeSwap();
        }

        _tTransition = 1;
        _inTransition = false;
        OnSelectableStateChanged(_selectableState);
    }

    private void OnTransitionStateChanged()
    {
        //use flag
        float tmpT = math.clamp(_tTransition, 0, 1);
        _tTransition = 0;
        _inTransition = true;
        if ((_transitionMode & TransitionMode.ColorTint) != 0)
        {
            ColorFloat current = ColorFloat.Lerp(_colorTweenStart, _colorTweenEnd, tmpT);
            StartColorTween(current, GetColorFromState(_selectableState));
        }

        if ((_transitionMode & TransitionMode.Transform) != 0)
        {
            Transform2D current = math.lerp(_transformTweenStart, _transformTweenEnd, tmpT);
            StartTransformTween(current, GetTransformFromState(_selectableState));
        }

        if ((_transitionMode & TransitionMode.SpriteSwap) != 0)
        {
            RefreshSpriteSwap();
        }

        if ((_transitionMode & TransitionMode.NodeSwap) != 0)
        {
            RefreshNodeSwap();
        }

        OnSelectableStateChanged(_selectableState);
    }

    private void StartColorTween(ColorFloat start, ColorFloat end)
    {
        _colorTweenStart = start;
        _colorTweenEnd = end;
    }

    private void UpdateColorTween(float t)
    {
        if (_transitionTarget == null)
        {
            return;
        }

        _transitionTarget.Color = ColorFloat.Lerp(_colorTweenStart, _colorTweenEnd, t);
    }

    private void StartTransformTween(Transform2D start, Transform2D end)
    {
        _transformTweenStart = start;
        _transformTweenEnd = end;
    }

    private void UpdateTransform(float t)
    {
        if (_transitionTarget == null)
        {
            return;
        }

        _transitionTarget.LocalTransform = math.lerp(_transformTweenStart, _transformTweenEnd, t);
    }

    private void RefreshSpriteSwap()
    {
        if (_transitionImageTarget == null)
        {
            return;
        }

        switch (_selectableState)
        {
            case SelectableState.Normal:
                _transitionImageTarget.Texture = ImageNormal;
                break;
            case SelectableState.Hover:
                _transitionImageTarget.Texture = ImageHover;
                break;
            case SelectableState.Pressing:
                _transitionImageTarget.Texture = ImagePressing;
                break;
            case SelectableState.Disabled:
                _transitionImageTarget.Texture = ImageDisabled ?? ImageNormal;
                break;
            default:
                break;
        }
    }

    private void RefreshNodeSwap()
    {
        bool fallbackToNormal = _selectableState == SelectableState.Disabled && NodeDisabled == null;
        if (NodeNormal != null)
        {
            NodeNormal.IsEnable = _selectableState == SelectableState.Normal || fallbackToNormal;
        }

        if (NodeHover != null)
        {
            NodeHover.IsEnable = _selectableState == SelectableState.Hover;
        }

        if (NodePressing != null)
        {
            NodePressing.IsEnable = _selectableState == SelectableState.Pressing;
        }

        if (NodeDisabled != null)
        {
            NodeDisabled.IsEnable = _selectableState == SelectableState.Disabled;
        }
    }

    private ColorFloat GetColorFromState(SelectableState state)
    {
        switch (state)
        {
            case SelectableState.Normal:
                return ColorNormal;
            case SelectableState.Hover:
                return ColorHover;
            case SelectableState.Pressing:
                return ColorPressing;
            case SelectableState.Disabled:
                return _hasColorDisabled ? _colorDisabled : _colorNormal;
            default:
                return ColorNormal;
        }
    }

    private Transform2D GetTransformFromState(SelectableState state)
    {
        switch (state)
        {
            case SelectableState.Normal:
                return TransformNormal;
            case SelectableState.Hover:
                return TransformHover;
            case SelectableState.Pressing:
                return TransformPressing;
            case SelectableState.Disabled:
                return TransformDisabled;
            default:
                return TransformNormal;
        }
    }


}