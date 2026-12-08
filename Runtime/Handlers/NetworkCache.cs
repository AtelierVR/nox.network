using System;
using System.Collections.Generic;
using Nox.CCK.Language;
using Nox.CCK.Mods.Assets;
using Nox.CCK.Network;
using Nox.CCK.Settings;
using Nox.CCK.Utils;
using Nox.Settings;
using Nox.UI.Declarative;
using Nox.UI.Declarative.Layouts;
using UnityEngine;
using Entry = Nox.CCK.Language.Language;

namespace Nox.Network.Runtime.Handlers {
	/// <summary>
	/// Debug row clearing the HTTP cache of the network module (<see cref="HttpCache"/>): the payloads kept for the
	/// images and the JSON documents already fetched, with their validators and their lifetime.
	/// <para>
	/// The row follows <see cref="HttpCache.Changed"/>: the value shown between its name and its button carries the
	/// state of the cache, so it updates as soon as a payload is stored, evicted or cleared, without the page having
	/// to poll it.
	/// </para>
	/// </summary>
	public sealed class NetworkCache : ButtonHandler, IDisposable {
		private readonly IAssetAPI _assets;
		private string _state;
		private string _text;

		public NetworkCache(IAssetAPI assets) {
			_assets = assets;
			SetLabel("settings.entry.debug.network_cache.label");
			Update();
			HttpCache.Changed.AddListener(OnCacheChanged);
		}

		public override string[] Path
			=> new[] {
				"debug",
				"network_cache"
			};

		public override int Order
			=> 100100;

		/// <summary>State of the cache: a change rebuilds the row with the new count and size.</summary>
		public override object Value
			=> _state;

		protected override GameObject GetPrefab()
			=> _assets?.GetAsset<GameObject>("settings:prefabs/button.prefab");

		/// <summary>
		/// Name of the entry, then the state of the cache stretched up to the button that clears it. The label keeps a
		/// minimum width like the one of a slider row, so the state starts at the same place from one row to the next.
		/// </summary>
		protected override UiNode UiRow(string labelKey, UiNode button) {
			var children = new List<UiNode>(3);

			if (!string.IsNullOrEmpty(labelKey))
				children.Add(Ui.Text(
					LanguageManager.Get(labelKey),
					Ui.Props(
						("style", UiLayout.SETTING_LABEL_STYLE),
						("width", "auto"),
						("min-width", "@number/min-width-control")
					)
				));

			children.Add(Ui.Text(
				_text ?? string.Empty,
				Ui.Props(
					("style", UiLayout.SETTING_VALUE_STYLE),
					("width", "fill")
				)
			));

			children.Add(button);

			return Ui.Row(
				Ui.Props(("style", UiLayout.SETTING_ROW_STYLE), ("width", "fill")),
				children.ToArray()
			);
		}

		public override void OnUpdated(IHandler handler)
			=> Update();

		public override void OnClick(Nox.Settings.IContext context)
			=> HttpCache.Clear();

		private void OnCacheChanged() {
			if (Signature() == _state)
				return;

			Update();
			SettingsNotifier.NotifyUpdated(this);
		}

		private void Update() {
			var entries = HttpCache.Count;

			_state = Signature();
			_text = entries == 0
				? new Entry("settings.debug.network_cache.state_empty")
				: new Entry(
					"settings.debug.network_cache.state",
					Units.FormatNumber(entries, 0),
					Units.FormatBytes(HttpCache.Bytes)
				);

			SetButtonText(
				entries == 0
					? "settings.debug.network_cache.empty"
					: "settings.debug.network_cache.clear"
			);

			SetInteractable(entries > 0);
		}

		private static string Signature()
			=> $"{HttpCache.Count}/{HttpCache.Bytes}";

		public void Dispose()
			=> HttpCache.Changed.RemoveListener(OnCacheChanged);
	}
}
