using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine.Events;
using UnityEngine.Networking;

namespace Nox.CCK.Network {
	/// <summary>
	/// Memory cache of the GET payloads of the client, keyed by URL. It keeps the body with the
	/// validators of the server (ETag, Last-Modified) and the lifetime of the response
	/// (Cache-Control max-age / Expires), so a page rendered again reuses the bytes instead of
	/// hitting the network, and revalidates with If-None-Match / If-Modified-Since once stale.
	/// </summary>
	public static class HttpCache {
		/// <summary>Budget of the cache; the least recently used payloads are dropped past it.</summary>
		private const long MAX_BYTES = 64L * 1024 * 1024;

		/// <summary>Lifetime of a response that declares none.</summary>
		private static readonly TimeSpan _dEFAULT_LIFETIME = TimeSpan.FromMinutes(5);

		public sealed class Entry {
			public byte[] Data;
			public string ETag;
			public string LastModified;
			public DateTime Expires;
			public long Used;
		}

		private static readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
		private static long _tick;
		private static long _bytes;

		/// <summary>Number of payloads held.</summary>
		public static int Count
			=> _entries.Count;

		/// <summary>Bytes held by the payloads.</summary>
		public static long Bytes
			=> _bytes;

		/// <summary>
		/// Raised once a public operation ended and the content of the cache may have changed: a payload stored,
		/// refreshed, evicted or cleared. Listeners compare <see cref="Count"/> and <see cref="Bytes"/> themselves,
		/// since a revalidation that keeps the same bytes changes nothing they show.
		/// </summary>
		public static readonly UnityEvent Changed = new();

		public static bool TryGet(string url, out Entry entry)
			=> _entries.TryGetValue(url ?? string.Empty, out entry)
				&& entry.Data is { Length: > 0 };

		/// <summary>Whether the payload can be used without asking the server.</summary>
		public static bool IsFresh(Entry entry)
			=> entry != null
				&& entry.Expires > DateTime.UtcNow;

		/// <summary>Stores a successful response with its validators and its lifetime.</summary>
		public static void Store(string url, UnityWebRequest request, byte[] data) {
			if (string.IsNullOrEmpty(url) || data is not { Length: > 0 })
				return;

			var lifetime = Lifetime(request);

			if (lifetime < TimeSpan.Zero) {
				Remove(url);
				NotifyChanged();
				return;
			}

			if (_entries.TryGetValue(url, out var entry))
				_bytes -= entry.Data?.LongLength ?? 0;
			else
				entry = new Entry();

			entry.Data = data;
			entry.ETag = Header(request, "ETag");
			entry.LastModified = Header(request, "Last-Modified");
			entry.Expires = DateTime.UtcNow + lifetime;
			entry.Used = ++_tick;

			_entries[url] = entry;
			_bytes += data.LongLength;

			Trim();
			NotifyChanged();
		}

		/// <summary>Bumps a payload the server confirmed as unchanged (304).</summary>
		public static void Refresh(string url, UnityWebRequest request) {
			if (!TryGet(url, out var entry))
				return;

			var lifetime = Lifetime(request);

			entry.Expires = lifetime < TimeSpan.Zero
				? DateTime.UtcNow
				: DateTime.UtcNow + lifetime;
			entry.ETag = Header(request, "ETag")
				?? entry.ETag;
			entry.LastModified = Header(request, "Last-Modified")
				?? entry.LastModified;
			entry.Used = ++_tick;
			NotifyChanged();
		}

		public static void Clear() {
			_entries.Clear();
			_bytes = 0;
			NotifyChanged();
		}

		private static void NotifyChanged()
			=> Changed.Invoke();

		private static void Trim() {
			while (_bytes > MAX_BYTES) {
				string oldest = null;
				var used = long.MaxValue;

				foreach (var pair in _entries) {
					if (pair.Value.Used >= used)
						continue;

					used = pair.Value.Used;
					oldest = pair.Key;
				}

				if (oldest == null)
					return;

				Remove(oldest);
			}
		}

		private static void Remove(string url) {
			if (!_entries.TryGetValue(url, out var entry))
				return;

			_entries.Remove(url);
			_bytes -= entry.Data?.LongLength ?? 0;
		}

		private static string Header(UnityWebRequest request, string name)
			=> request != null
				? request.GetResponseHeader(name)
				: null;

		/// <summary>Lifetime the response declares; negative when it must not be stored.</summary>
		private static TimeSpan Lifetime(UnityWebRequest request) {
			var cacheControl = Header(request, "Cache-Control");

			if (!string.IsNullOrEmpty(cacheControl)) {
				var lower = cacheControl.ToLowerInvariant();

				if (lower.Contains("no-store"))
					return TimeSpan.FromSeconds(-1);

				var maxAge = Directive(lower, "max-age=");

				if (maxAge >= 0)
					return TimeSpan.FromSeconds(maxAge);
			}

			var expires = Header(request, "Expires");

			if (!string.IsNullOrEmpty(expires)
				&& DateTime.TryParse(
					expires,
					CultureInfo.InvariantCulture,
					DateTimeStyles.AdjustToUniversal
						| DateTimeStyles.AssumeUniversal,
					out var date)) {
				var lifetime = date - DateTime.UtcNow;
				return lifetime > TimeSpan.Zero
					? lifetime
					: TimeSpan.Zero;
			}

			return _dEFAULT_LIFETIME;
		}

		private static int Directive(string value, string name) {
			var index = value.IndexOf(name, StringComparison.Ordinal);

			if (index < 0)
				return -1;

			index += name.Length;

			var end = index;
			while (end < value.Length && char.IsDigit(value[end]))
				end++;

			return end > index
				? int.Parse(
					value.Substring(index, end - index),
					CultureInfo.InvariantCulture
				) : -1;
		}
	}
}
