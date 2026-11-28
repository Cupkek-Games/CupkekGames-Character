using System;
using System.Collections.Generic;
using UnityEngine;

namespace CupkekGames.Character
{
  /// <summary>
  /// Composes a character's face each frame and writes every channel once. Layers, bottom up:
  /// <list type="number">
  /// <item>the expression layer: a crossfade from a snapshot of the current face to a target
  /// <see cref="FaceExpressionSO"/> (absent channels = 0), returning to <see cref="Rest"/> when a
  /// timed <see cref="Play(FaceExpressionSO, float)"/> ends; a timed play with a priority
  /// (<see cref="Play(FaceExpressionSO, float, float, int)"/>) is never cut by a weaker one while it holds;</item>
  /// <item>the blink: <see cref="Blink01"/> closes the <see cref="BlinkChannels"/>, gated by the
  /// expressions' <see cref="FaceBlinkPolicy"/> (the gate crossfades with the face);</item>
  /// <item>mid-path corrections: each written channel drives its <c>X_mid</c> shape.</item>
  /// </list>
  /// The rig binds every child mesh with shape keys (minus <see cref="_exclude"/>), and the
  /// channels other components add (<see cref="AddChannel"/>): a blush or a sweat drop is a
  /// channel like any shape key, so an expression lists it and it fades with the face. Channels
  /// no expression or blink ever touched are never written, so body shape keys keep their values.
  /// </summary>
  [DisallowMultipleComponent]
  public class FaceController : MonoBehaviour
  {
    public static readonly string[] DefaultBlinkChannels = { "eyeBlinkLeft", "eyeBlinkRight" };

    [Tooltip("The face this character returns to after a timed expression.")]
    [SerializeField] private FaceExpressionSO _rest;

    [Tooltip("Channels the blink closes (to 100).")]
    [SerializeField] private List<string> _blinkChannels = new(DefaultBlinkChannels);

    [Tooltip("Child meshes with shape keys that are not part of the face.")]
    [SerializeField] private List<SkinnedMeshRenderer> _exclude = new();

    public event Action<FaceExpressionSO> ExpressionChanged;

    private FaceRig _rig;
    private readonly List<KeyValuePair<string, Action<float>>> _sinks = new();

    // Expression layer, keyed by channel name so a rig rebuild keeps the state.
    private readonly Dictionary<string, float> _from = new();
    private readonly Dictionary<string, float> _to = new();
    private readonly Dictionary<string, float> _value = new();
    private readonly List<string> _touched = new();
    private readonly HashSet<string> _touchedSet = new();
    private readonly HashSet<string> _blinkSet = new();

    private FaceExpressionSO _target;
    private bool _hasTarget;
    private float _fadeStart;
    private float _fadeSeconds;
    private float _fromGate = 1f;
    private float _toGate = 1f;
    private float _gate = 1f;
    private float _holdUntil = -1f;
    // The priority of the timed expression holding now (Play with a priority); a plain Play holds at the top.
    private int _priority = int.MaxValue;
    private float _blink01;

    public FaceRig Rig
    {
      get
      {
        EnsureRig();
        return _rig;
      }
    }

    public FaceExpressionSO Rest => _rest;

    /// <summary>The expression the face is showing or fading to.</summary>
    public FaceExpressionSO Current => _target;

    public IReadOnlyList<string> BlinkChannels => _blinkChannels;

    /// <summary>How closed the blink holds the eyes, 0..1. Written by <see cref="Blinker"/>.</summary>
    public float Blink01
    {
      get => _blink01;
      set => _blink01 = Mathf.Clamp01(value);
    }

    /// <summary>Whether blinking currently shows (1) or is suppressed by the expression (0).</summary>
    public float BlinkGate => _gate;

    public bool HasChannel(string name) => Rig.HasChannel(name);

    /// <summary>Every child mesh with shape keys, minus the exclude list: what the rig binds.</summary>
    public List<SkinnedMeshRenderer> CollectRenderers()
    {
      var renderers = new List<SkinnedMeshRenderer>();
      foreach (SkinnedMeshRenderer renderer in GetComponentsInChildren<SkinnedMeshRenderer>(true))
      {
        if (renderer.sharedMesh == null || renderer.sharedMesh.blendShapeCount == 0) continue;
        if (_exclude.Contains(renderer)) continue;
        renderers.Add(renderer);
      }

      return renderers;
    }

    /// <summary>
    /// Adds a channel that is not a shape key: the face composes it like any other (expressions
    /// list it, it fades with them) and hands <paramref name="write"/> its weight, 0 to 100,
    /// whenever it changes. Several writers can share a name.
    /// </summary>
    public void AddChannel(string name, Action<float> write)
    {
      if (string.IsNullOrEmpty(name)) throw new ArgumentException("A face channel needs a name.", nameof(name));
      if (write == null) throw new ArgumentNullException(nameof(write));
      _sinks.Add(new KeyValuePair<string, Action<float>>(name, write));
      Touch(name);
      if (_rig != null) RebuildRig();
    }

    /// <summary>Removes a channel <see cref="AddChannel"/> added.</summary>
    public void RemoveChannel(string name, Action<float> write)
    {
      int index = _sinks.FindIndex(sink => sink.Key == name && sink.Value == write);
      if (index < 0) return;
      _sinks.RemoveAt(index);
      if (_rig != null) RebuildRig();
    }

    /// <summary>Rebind after meshes were added, removed or swapped under this character.</summary>
    public void RebuildRig()
    {
      _rig = FaceRig.Build(CollectRenderers(), _sinks);
      _blinkSet.Clear();
      foreach (string channel in _blinkChannels)
      {
        if (string.IsNullOrEmpty(channel)) continue;
        _blinkSet.Add(channel);
        Touch(channel);
      }
    }

    /// <summary>Show <paramref name="expression"/> with its own blend time.</summary>
    /// <param name="holdSeconds">Seconds from now until the face returns to rest; 0 or less holds until the next call.</param>
    public void Play(FaceExpressionSO expression, float holdSeconds = 0f)
    {
      if (expression == null) throw new ArgumentNullException(nameof(expression));
      Play(expression, holdSeconds, expression.BlendSeconds);
    }

    public void Play(FaceExpressionSO expression, float holdSeconds, float blendSeconds)
    {
      if (expression == null) throw new ArgumentNullException(nameof(expression));
      PlayAt(expression, holdSeconds, blendSeconds, Time.time);
    }

    /// <summary>
    /// <see cref="Play(FaceExpressionSO, float, float)"/> unless a timed expression of a higher <paramref name="priority"/>
    /// is still holding: then nothing, and false. A flinch never cuts a shout, and fast cuts never flicker; a plain
    /// <see cref="Play(FaceExpressionSO, float, float)"/> always cuts.
    /// </summary>
    public bool Play(FaceExpressionSO expression, float holdSeconds, float blendSeconds, int priority)
    {
      if (expression == null) throw new ArgumentNullException(nameof(expression));
      if (_holdUntil >= 0f && Time.time < _holdUntil && priority < _priority) return false;
      PlayAt(expression, holdSeconds, blendSeconds, Time.time);
      _priority = priority;
      return true;
    }

    /// <summary>Jump straight to <paramref name="expression"/> and write it now (works in edit mode).</summary>
    public void Snap(FaceExpressionSO expression)
    {
      if (expression == null) throw new ArgumentNullException(nameof(expression));
      PlayAt(expression, 0f, 0f, Time.time);
      ApplyNow();
    }

    /// <summary>Return to rest now.</summary>
    public void Clear() => Clear(_rest != null ? _rest.BlendSeconds : 0f);

    public void Clear(float blendSeconds)
    {
      _holdUntil = -1f;
      BeginFade(_rest, blendSeconds, Time.time);
    }

    /// <summary>
    /// Change the face this character rests on (a mood face, say). If it is resting now,
    /// it fades to the new rest; a timed expression in progress returns to it when it ends.
    /// </summary>
    public void SetRest(FaceExpressionSO rest)
    {
      bool resting = _holdUntil < 0f && _target == _rest;
      _rest = rest;
      if (resting) BeginFade(_rest, _rest != null ? _rest.BlendSeconds : 0f, Time.time);
    }

    /// <summary>Finish the current fade and write the face now. For edit-mode preview and Timeline scrubbing.</summary>
    public void ApplyNow()
    {
      EnsureRig();
      _rig.Invalidate();
      _fadeSeconds = 0f;
      Compose(1f);
    }

    internal void PlayAt(FaceExpressionSO expression, float holdSeconds, float blendSeconds, float now)
    {
      BeginFade(expression, blendSeconds, now);
      _holdUntil = holdSeconds > 0f ? now + holdSeconds : -1f;
      _priority = int.MaxValue;
    }

    internal void Evaluate(float now)
    {
      EnsureRig();

      if (_holdUntil >= 0f && now >= _holdUntil)
      {
        float start = _holdUntil;
        _holdUntil = -1f;
        BeginFade(_rest, _rest != null ? _rest.BlendSeconds : 0f, start);
      }

      float t = _fadeSeconds <= 0f ? 1f : Mathf.Clamp01((now - _fadeStart) / _fadeSeconds);
      Compose(t * t * (3f - 2f * t));
    }

    private void OnEnable()
    {
      EnsureRig();
      if (!_hasTarget && _rest != null) BeginFade(_rest, 0f, Time.time);
    }

    private void LateUpdate()
    {
      Evaluate(Time.time);
    }

    private void EnsureRig()
    {
      if (_rig == null) RebuildRig();
    }

    private void BeginFade(FaceExpressionSO expression, float seconds, float start)
    {
      // Snapshot the face as it stands, so a new fade starts where the last one got to.
      _from.Clear();
      foreach (KeyValuePair<string, float> pair in _value) _from[pair.Key] = pair.Value;
      _fromGate = _gate;

      _to.Clear();
      if (expression != null)
      {
        foreach (FaceWeight weight in expression.Weights)
        {
          if (string.IsNullOrEmpty(weight.Name)) continue;
          _to[weight.Name] = weight.Weight;
          Touch(weight.Name);
        }
      }

      _toGate = expression == null || expression.Blink == FaceBlinkPolicy.Allow ? 1f : 0f;
      _target = expression;
      _hasTarget = true;
      _fadeStart = start;
      _fadeSeconds = Mathf.Max(0f, seconds);

      ExpressionChanged?.Invoke(expression);
    }

    private void Compose(float s)
    {
      _gate = Mathf.Lerp(_fromGate, _toGate, s);
      float blink = _blink01 * _gate;

      for (int i = 0; i < _touched.Count; i++)
      {
        string name = _touched[i];
        _from.TryGetValue(name, out float from);
        _to.TryGetValue(name, out float to);
        float value = Mathf.Lerp(from, to, s);
        _value[name] = value;

        if (!_rig.TryGetChannel(name, out FaceRig.Channel channel)) continue;

        float final = blink > 0f && _blinkSet.Contains(name) ? Mathf.Lerp(value, 100f, blink) : value;
        _rig.Write(channel, final);
      }
    }

    private void Touch(string name)
    {
      if (_touchedSet.Add(name)) _touched.Add(name);
    }
  }
}
