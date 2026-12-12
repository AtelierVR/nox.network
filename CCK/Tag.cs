using System;

namespace Nox.CCK.Network {
	public readonly struct Tag : IEquatable<Tag> {
		public const string ADM = "adm";
		public const string DFT = "dft";
		public const string USR = "usr";
		public const string SYS = "sys";
		public const string UPS = "ups";

		private const char SEPARATOR = ':';

		public string Prefix { get; }
		public string Value { get; }

		public string Full
			=> Prefix + SEPARATOR + Value;

		public bool IsValid
			=> IsValidPrefix(Prefix)
				&& IsValidValue(Value);

		public Tag(string prefix, string value) {
			Prefix = prefix;
			Value  = value;
		}

		public static Tag Parse(string raw)
			=> TryParse(raw, out var tag)
				? tag
				: default;

		public static bool TryParse(string raw, out Tag tag) {
			tag = default;
			if (string.IsNullOrEmpty(raw))
				return false;

			var index = raw.IndexOf(SEPARATOR);
			if (index <= 0 || index == raw.Length - 1)
				return false;

			var prefix = raw[..index];
			var value  = raw[(index + 1)..];
			if (!IsValidPrefix(prefix) || !IsValidValue(value))
				return false;

			tag = new Tag(prefix, value);
			return true;
		}

		public static bool IsValidPrefix(string prefix)
			=> prefix == ADM
				|| prefix == DFT
				|| prefix == USR
				|| prefix == SYS
				|| prefix == UPS;

		public static bool IsValidValue(string value) {
			if (string.IsNullOrEmpty(value))
				return false;

			foreach (var c in value)
				if (!((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '_'))
					return false;

			return true;
		}

		public bool Equals(Tag other)
			=> string.Equals(Prefix, other.Prefix, StringComparison.Ordinal)
			&& string.Equals(Value, other.Value, StringComparison.Ordinal);

		public override bool Equals(object obj)
			=> obj is Tag other && Equals(other);

		public override int GetHashCode()
			=> ((Prefix ?? string.Empty).GetHashCode() * 397) ^ (Value ?? string.Empty).GetHashCode();

		public override string ToString()
			=> Full;

		public static implicit operator Tag(string raw)
			=> Parse(raw);

		public static implicit operator string(Tag tag)
			=> tag.Full;

		public static bool operator ==(Tag a, Tag b)
			=> a.Equals(b);

		public static bool operator !=(Tag a, Tag b)
			=> !a.Equals(b);
	}
}
