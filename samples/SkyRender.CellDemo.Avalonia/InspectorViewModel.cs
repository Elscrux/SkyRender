using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using SkyRender.Viewport.Host;

namespace SkyRender.CellDemo.Avalonia;

/// <summary>The inspector panel's state, bound two-way from the XAML — no code-behind
/// field shuffling. <see cref="Update"/> applies the reference's live state (a gizmo drag
/// fires it per frame); the property setters apply the user's edits and raise
/// <see cref="EditRequested"/> so the window pushes the full state through the host API.
///
/// <para>The loop stays stable without focus tracking: every property write is
/// equality-guarded, so an echo that carries what was just pushed raises nothing and a
/// control keeps its in-progress text; a field the user has not committed keeps the view
/// model's value, which is the live one.</para>
///
/// <para>Units: the rotation properties are degrees (what the editor shows); the state
/// carries radians, converted at the boundary. Everything else is the state's own unit.</para>
/// </summary>
public sealed class InspectorViewModel : INotifyPropertyChanged
{
    private ReferenceState? _state;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>The user edited a field: the full new state, for the window to push
    /// through <see cref="ViewportEditorApi.UpdateReference"/>.</summary>
    public event Action<ReferenceState>? EditRequested;

    private bool _hasTarget;
    private string _keyText = "Nothing selected.";
    private string _label = "";
    private decimal? _posX, _posY, _posZ;
    private decimal? _rotX, _rotY, _rotZ;
    private decimal? _scale;
    private bool _enabled;
    private bool _boundsVisible;
    private decimal? _boundsX, _boundsY, _boundsZ;
    private IReadOnlyList<string> _animations = [];
    private string? _selectedAnimation;
    private string _currentAnimation = "—";

    public bool HasTarget { get => _hasTarget; private set => Set(ref _hasTarget, value); }
    public string KeyText { get => _keyText; private set => Set(ref _keyText, value); }

    public string Label
    {
        get => _label;
        set
        {
            if (!Set(ref _label, value) || _state is not { } state) return;
            _state = state with { Label = value ?? "" };
            EditRequested?.Invoke(_state);
        }
    }

    public decimal? PositionX { get => _posX; set => EditFloat(ref _posX, value,
        (s, v) => s with { Position = s.Position with { X = v } }, s => s.Position.X); }
    public decimal? PositionY { get => _posY; set => EditFloat(ref _posY, value,
        (s, v) => s with { Position = s.Position with { Y = v } }, s => s.Position.Y); }
    public decimal? PositionZ { get => _posZ; set => EditFloat(ref _posZ, value,
        (s, v) => s with { Position = s.Position with { Z = v } }, s => s.Position.Z); }

    public decimal? RotationX { get => _rotX; set => EditFloat(ref _rotX, value,
        (s, v) => s with { RotationRadians = s.RotationRadians with { X = v * MathF.PI / 180f } },
        s => s.RotationRadians.X * 180f / MathF.PI); }
    public decimal? RotationY { get => _rotY; set => EditFloat(ref _rotY, value,
        (s, v) => s with { RotationRadians = s.RotationRadians with { Y = v * MathF.PI / 180f } },
        s => s.RotationRadians.Y * 180f / MathF.PI); }
    public decimal? RotationZ { get => _rotZ; set => EditFloat(ref _rotZ, value,
        (s, v) => s with { RotationRadians = s.RotationRadians with { Z = v * MathF.PI / 180f } },
        s => s.RotationRadians.Z * 180f / MathF.PI); }

    public decimal? Scale { get => _scale; set => EditFloat(ref _scale, value,
        (s, v) => s with { Scale = v }, s => s.Scale); }

    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (!Set(ref _enabled, value) || _state is not { } state) return;
            _state = state with { Enabled = value };
            EditRequested?.Invoke(_state);
        }
    }

    public bool BoundsVisible { get => _boundsVisible; private set => Set(ref _boundsVisible, value); }
    public decimal? BoundsX { get => _boundsX; set => EditBounds(ref _boundsX, value, 0); }
    public decimal? BoundsY { get => _boundsY; set => EditBounds(ref _boundsY, value, 1); }
    public decimal? BoundsZ { get => _boundsZ; set => EditBounds(ref _boundsZ, value, 2); }

    public IReadOnlyList<string> Animations { get => _animations; private set => Set(ref _animations, value); }
    public string? SelectedAnimation { get => _selectedAnimation; set => Set(ref _selectedAnimation, value); }
    public string CurrentAnimation { get => _currentAnimation; private set => Set(ref _currentAnimation, value); }

    /// <summary>The clip picked in the animation list, for the Play button.</summary>
    public string? ChosenAnimation => SelectedAnimation;

    /// <summary>Applies the reference's live state; null clears the panel.
    /// <paramref name="keyText"/> is the record key shown in the header (defaults to the
    /// label when not given).</summary>
    public void Update(ReferenceState? state, string? keyText = null)
    {
        if (state is not { } s)
        {
            _state = null;
            HasTarget = false;
            KeyText = "Nothing selected.";
            ClearAnimations();
            return;
        }
        _state = s;
        HasTarget = true;
        KeyText = keyText ?? s.Label;
        Set(ref _label, s.Label, nameof(Label));
        SetD(ref _posX, s.Position.X, nameof(PositionX));
        SetD(ref _posY, s.Position.Y, nameof(PositionY));
        SetD(ref _posZ, s.Position.Z, nameof(PositionZ));
        SetD(ref _rotX, s.RotationRadians.X * 180f / MathF.PI, nameof(RotationX));
        SetD(ref _rotY, s.RotationRadians.Y * 180f / MathF.PI, nameof(RotationY));
        SetD(ref _rotZ, s.RotationRadians.Z * 180f / MathF.PI, nameof(RotationZ));
        SetD(ref _scale, s.Scale, nameof(Scale));
        Set(ref _enabled, s.Enabled, nameof(Enabled));
        Set(ref _boundsVisible, s.Bounds is { }, nameof(BoundsVisible));
        if (s.Bounds is { } bounds)
        {
            SetD(ref _boundsX, bounds.X, nameof(BoundsX));
            SetD(ref _boundsY, bounds.Y, nameof(BoundsY));
            SetD(ref _boundsZ, bounds.Z, nameof(BoundsZ));
        }
    }

    /// <summary>The animation list and the clip currently playing (null = none).</summary>
    public void SetAnimations(IReadOnlyList<string> clips, string? current)
    {
        Animations = clips;
        Set(ref _selectedAnimation, current, nameof(SelectedAnimation));
        Set(ref _currentAnimation, current ?? "—", nameof(CurrentAnimation));
    }

    /// <summary>Clears the animation list (nothing selected, or the reference left).</summary>
    public void ClearAnimations()
    {
        Animations = [];
        Set(ref _selectedAnimation, null, nameof(SelectedAnimation));
        Set(ref _currentAnimation, "—", nameof(CurrentAnimation));
    }

    /// <summary>A user edit of a numeric field: store it, fold it into the held state and
    /// ask for a push. A null (a cleared field) keeps the state's value — the same
    /// fallback the renderer's own clamps use.</summary>
    private void EditFloat(ref decimal? field, decimal? value,
        Func<ReferenceState, float, ReferenceState> apply, Func<ReferenceState, float> read)
    {
        if (!Set(ref field, value) || _state is not { } state) return;
        _state = apply(state, value is { } d ? (float)d : read(state));
        EditRequested?.Invoke(_state);
    }

    private void EditBounds(ref decimal? field, decimal? value, int axis)
    {
        if (!Set(ref field, value) || _state?.Bounds is not { } bounds) return;
        var v = value ?? (decimal)(axis switch { 0 => bounds.X, 1 => bounds.Y, _ => bounds.Z });
        _state = _state with { Bounds = axis switch
        {
            0 => bounds with { X = (float)v },
            1 => bounds with { Y = (float)v },
            _ => bounds with { Z = (float)v },
        } };
        EditRequested?.Invoke(_state);
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    private void SetD(ref decimal? field, float value, [CallerMemberName] string? name = null) =>
        Set(ref field, (decimal)value, name);
}
