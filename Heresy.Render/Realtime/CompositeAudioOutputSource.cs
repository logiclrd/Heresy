using System;
using System.Collections.Generic;

using Heresy.Render.Filters;

namespace Heresy.Render.Realtime;

/// <summary>
/// Producer-thread-only ownership callbacks. The owner must verify the
/// expected render slot on replacement. Retirement transfers a source
/// and its scheduler to deferred, non-render-thread cleanup; neither
/// callback may block, dispose resources, or allocate on the render path.
/// </summary>
public interface IRenderSourceOwner
{
	void ReplaceRenderSource(IAudioOutputSource expected,
		IAudioOutputSource? replacement, FirPreparationScheduler? scheduler);
	void RetireRenderSource(IAudioOutputSource source, FirPreparationScheduler? scheduler);
}

/// <summary>
/// Transitional render graph: one logical active source and zero or more
/// independently fading predecessors. All mutation and Render calls are
/// serialized on the owning producer. The owner installs this object
/// before calling ReplaceActive. When no retiring children remain, this
/// object replaces itself with the direct active source (or null).
/// </summary>
public sealed class CompositeAudioOutputSource : IAudioOutputSource
{
	private readonly record struct Member(
		IAudioOutputSource Source, FirPreparationScheduler? Scheduler);

	private struct FadingMember(Member member)
	{
		public readonly Member Member = member;
		public int Position;
	}

	private readonly IRenderSourceOwner _owner;
	private readonly List<FadingMember> _fading = new();
	private readonly float[] _scratch;
	private readonly float[] _gains;
	private Member? _active;
	private bool _replaced;

	public CompositeAudioOutputSource(IRenderSourceOwner owner,
		IAudioOutputSource active, FirPreparationScheduler? scheduler,
		int maximumBlockFrames, int fadeFrames)
	{
		_owner = owner ?? throw new ArgumentNullException(nameof(owner));
		ArgumentNullException.ThrowIfNull(active);
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBlockFrames);
		ArgumentOutOfRangeException.ThrowIfLessThan(fadeFrames, 2);
		Format = active.Format;
		_active = new Member(active, scheduler);
		_scratch = new float[checked(maximumBlockFrames * Format.ChannelCount)];
		_gains = new float[fadeFrames];
		_gains[0] = 1;
		for (int i = 1; i < fadeFrames - 1; i++)
			_gains[i] = (float)(0.5 * (1.0 + Math.Cos(Math.PI * i / (fadeFrames - 1))));
		_gains[^1] = 0;
	}

	public AudioOutputFormat Format { get; }
	public IAudioOutputSource? ActiveSource => _active?.Source;
	public int FadingCount => _fading.Count;

	/// <summary>
	/// Change the logical source at a producer boundary. Ordinary replacement
	/// starts the former active source's fade at unity. Natural completion
	/// retires the completed source without another output fade. Already
	/// fading members retain their independent frame positions. This method,
	/// unlike Render, may grow the membership list.
	/// </summary>
	public void ReplaceActive(IAudioOutputSource? replacement,
		FirPreparationScheduler? scheduler = null, bool naturallyCompleted = false)
	{
		CheckInstalled();
		if (naturallyCompleted && replacement is not null)
			throw new ArgumentException("Natural completion only detaches the active source.", nameof(replacement));
		if (replacement is null && scheduler is not null)
			throw new ArgumentException("A detached source cannot have a scheduler.", nameof(scheduler));
		if (replacement is not null && replacement.Format != Format)
			throw new ArgumentException("Replacement must match the output format.", nameof(replacement));
		if (ReferenceEquals(_active?.Source, replacement))
		{
			if (!ReferenceEquals(_active?.Scheduler, scheduler))
				throw new ArgumentException("The existing source must retain its scheduler.", nameof(scheduler));
			return;
		}
		for (int i = 0; i < _fading.Count; i++)
			if (ReferenceEquals(_fading[i].Member.Source, replacement))
				throw new ArgumentException("A retiring source cannot be reattached.", nameof(replacement));

		if (_active is { } prior)
		{
			if (naturallyCompleted)
				_owner.RetireRenderSource(prior.Source, prior.Scheduler);
			else
				_fading.Add(new FadingMember(prior));
		}
		_active = replacement is null ? null : new Member(replacement, scheduler);
		CollapseIfPossible();
	}

	public void Render(int frameCount, Span<float> destination)
	{
		CheckInstalled();
		if (frameCount < 0 || frameCount > _scratch.Length / Format.ChannelCount
			|| destination.Length != checked(frameCount * Format.ChannelCount))
			throw new ArgumentException("Invalid composite render block.", nameof(frameCount));
		if (frameCount == 0) return;
		destination.Clear();
		if (_active is { } active)
			RenderMember(active, frameCount, destination);

		int channels = Format.ChannelCount;
		for (int i = 0; i < _fading.Count;)
		{
			FadingMember fading = _fading[i];
			int count = Math.Min(frameCount, _gains.Length - fading.Position);
			Span<float> scratch = _scratch.AsSpan(0, count * channels);
			scratch.Clear();
			RenderMember(fading.Member, count, scratch);
			for (int frame = 0; frame < count; frame++)
			{
				float gain = _gains[fading.Position + frame];
				int offset = frame * channels;
				for (int channel = 0; channel < channels; channel++)
					destination[offset + channel] += scratch[offset + channel] * gain;
			}
			fading.Position += count;
			if (fading.Position == _gains.Length)
			{
				_fading.RemoveAt(i);
				_owner.RetireRenderSource(fading.Member.Source, fading.Member.Scheduler);
			}
			else
			{
				_fading[i] = fading;
				i++;
			}
		}

		// There is no polling or Simplify() call in the direct render path.
		CollapseIfPossible();
	}

	/// <summary>
	/// Quiesced producer/owner teardown, after any in-flight Render returns.
	/// Transfers every remaining member to retirement, without rendering
	/// extra frames. The caller handles cooperative interruption separately.
	/// </summary>
	public void Abandon()
	{
		CheckInstalled();
		if (_active is { } active)
			_owner.RetireRenderSource(active.Source, active.Scheduler);
		_active = null;
		for (int i = 0; i < _fading.Count; i++)
		{
			Member member = _fading[i].Member;
			_owner.RetireRenderSource(member.Source, member.Scheduler);
		}
		_fading.Clear();
		CollapseIfPossible();
	}

	private static void RenderMember(Member member, int frames, Span<float> output)
	{
		IFirPreparationAudioSource? preparing = member.Scheduler is not null
			? member.Source as IFirPreparationAudioSource : null;
		preparing?.AdoptPreparedFirControls();
		member.Source.Render(frames, output);
		if (preparing is not null)
			preparing.QueuePendingFirControls(member.Scheduler!);
	}

	private void CollapseIfPossible()
	{
		if (_fading.Count != 0) return;
		Member? active = _active;
		_active = null;
		_replaced = true;
		_owner.ReplaceRenderSource(this, active?.Source, active?.Scheduler);
	}

	private void CheckInstalled()
	{
		if (_replaced)
			throw new InvalidOperationException("A retired composite cannot be used again.");
	}
}
