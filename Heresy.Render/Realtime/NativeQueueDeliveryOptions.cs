using System;

namespace Heresy.Render.Realtime;

/// <summary>Native-queue delivery policy, evaluated before device open.
/// Keep environment access in the backend; the UI requests protection
/// through the session capability, independent of backend selection.</summary>
public readonly record struct NativeQueueDeliveryOptions(
	bool Push, bool Elastic, int QueueMilliseconds, int FadeMilliseconds)
{
	public static NativeQueueDeliveryOptions Parse(string? push, string? elastic,
		string? queueMilliseconds, string? fadeMilliseconds)
	{
		if (!Enabled(push, "HERESY_SDL_PUSH"))
			return new(false, false, 0, 0);
		bool useElastic = Enabled(elastic, "HERESY_SDL_ELASTIC");
		return new(true, useElastic,
			Milliseconds(queueMilliseconds, useElastic ? 60 : 150, 20, 2000, "HERESY_SDL_PUSH_MS"),
			Milliseconds(fadeMilliseconds, 20, 1, 5000, "HERESY_SDL_FADE_MS"));
	}

	private static bool Enabled(string? value, string name)
		=> value switch
		{
			null or "" or "1" => true,
			"0" => false,
			_ => throw new ArgumentException(name + " must be 0 or 1."),
		};

	private static int Milliseconds(string? value, int fallback, int minimum, int maximum, string name)
	{
		if (string.IsNullOrEmpty(value)) return fallback;
		if (!int.TryParse(value, out int result) || result < minimum || result > maximum)
			throw new ArgumentException($"{name} must be an integer from {minimum} to {maximum}.");
		return result;
	}

	public int QueueFrames(int rate) => ToFrames(rate, QueueMilliseconds);
	public int FadeFrames(int rate) => Math.Max(2, ToFrames(rate, FadeMilliseconds));

	private static int ToFrames(int rate, int milliseconds)
	{
		ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rate);
		return checked((int)(((long)rate * milliseconds + 999) / 1000));
	}
}
