using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nox.CCK.Language;
using Nox.CCK.Mods.Cores;
using Nox.CCK.Mods.Initializers;
using Nox.CCK.Network;
using Nox.CCK.Network.Assets;
using Nox.CCK.Utils;
using Nox.Network.Assets;
using Nox.Network.Runtime.Handlers;
using Nox.Network.Runtime.Modules;
using Nox.Scripting;
using Nox.Settings;
using UnityEditor;
using UnityEngine;
using UnityEngine.Networking;
using Logger = Nox.CCK.Utils.Logger;

namespace Nox.Network.Runtime {
	public class Main : IMainModInitializer, INetworkAPI {
		private IModCoreAPI _coreAPI;
		private static Main _instance;
		private LanguagePack _language;
		private NetworkCache _settings;

		private static IScriptingAPI ScriptingAPI
			=> _instance._coreAPI.ModAPI
				.GetMod("scripting")
				?.GetInstance<IScriptingAPI>();

		private static ISettingAPI SettingsAPI
			=> _instance?._coreAPI?.ModAPI
				.GetMod("settings")
				?.GetInstance<ISettingAPI>();

		public void OnInitialize(IModCoreAPI api) {
			_coreAPI = api;
			_instance = this;
			_language = _coreAPI.AssetAPI.GetAsset<LanguagePack>("langpack.asset");
			LanguageManager.AddPack(_language);
			RequestExtension.OnCreated.AddListener(OnBeforeRequest);
			ScriptingAPI?.RegisterModule(HttpModule.Module);
			ScriptingAPI?.RegisterConverter(HttpModule.BodyConverter);
			ScriptingAPI?.RegisterConverter(HttpModule.RequestConverter);
			ScriptingAPI?.RegisterConverter(HttpModule.CertificateConverter);
			ScriptingAPI?.RegisterModule(TcpModule.Module);
			ScriptingAPI?.RegisterConverter(TcpModule.SocketConverter);
		}
		private void OnBeforeRequest(Request arg0) {
			if (_coreAPI == null) return;
			var headers = new Dictionary<string, string>();

			var builder = new StringBuilder();
			builder.Clear();
			builder.Append(Application.productName);
			builder.Append('/');
			builder.Append(Application.version);
			builder.Append(' ');
			builder.Append(Constants.ProtocolIdentifier);
			builder.Append('/');
			builder.Append(Constants.ProtocolVersion);
			builder.Append(" (en=");
			builder.Append(EngineExtensions.CurrentEngine.GetEngineName());
			builder.Append("; pn=");
			builder.Append(PlatformExtensions.CurrentPlatform.GetPlatformName());
			builder.Append(')');

			headers["user-agent"] = builder.ToString();
			headers["x-uuid"] = SystemInfo.deviceUniqueIdentifier;
			headers["x-powered-by"] = "Nox";

			builder.Clear();

			var mods = _coreAPI.ModAPI.GetMods();
			var first = true;

			foreach (var mod in mods) {
				if (mod?.IsLoaded != true) continue;

				var metadata = mod.Metadata;
				if (metadata == null) continue;

				if (!first) builder.Append("; ");
				builder.Append(metadata.Id);
				builder.Append('/');
				builder.Append(metadata.Version);
				first = false;
			}

			headers["x-nox-mods"] = builder.ToString();

			foreach (var header in headers)
				arg0.SetRequestHeader(header.Key, header.Value);
		}

		#if UNITY_EDITOR
		[MenuItem("Nox/Tests/Network Upload")]
		public static void TestUpload()
			=> _instance?.TestUploadAsync().Forget();

		public async UniTask TestUploadAsync() {
			var req = RequestExtension.To("https://httpbin.org/post");
			req.method = RequestExtension.Method.POST;

			var rng = new System.Random();
			var randomBytes = new byte[rng.Next(16, 128)];
			rng.NextBytes(randomBytes);

			req.SetBody(new List<IMultipartFormSection>() {
				new MultipartFormDataSection("test_field", "test_value"),
				new MultipartFormFileSection("file", randomBytes, "test_file.txt", "text/plain")
			});

			if (await RequestExtension.Send(req) && req.responseCode == 200)
				Logger.LogDebug("Upload successful! " + await req.Text(), tag: "TestNetwork");
			else Logger.LogWarning($"Upload failed with code {req.responseCode}", tag: "TestNetwork");
		}
		#endif

		/// <summary>
		/// Adds the cache row to the settings document. Runs once every mod is initialized, so the settings module
		/// (an optional dependency) already exposes its <see cref="ISettingAPI"/>.
		/// </summary>
		public void OnPostInitializeMain() {
			_settings = new NetworkCache(_coreAPI?.AssetAPI);
			SettingsAPI?.Add(_settings);
			#if UNITY_EDITOR
			TestUploadAsync().Forget();
			#endif
		}

		public void OnDispose() {
			if (_settings != null) {
				_settings.Dispose();
				SettingsAPI?.Remove(_settings.Path);
				_settings = null;
			}

			LanguageManager.RemovePack(_language);
			_language = null;
			RequestExtension.OnCreated.RemoveListener(OnBeforeRequest);
			ScriptingAPI?.UnregisterModule(HttpModule.Module);
			ScriptingAPI?.UnregisterConverter(HttpModule.BodyConverter);
			ScriptingAPI?.UnregisterConverter(HttpModule.RequestConverter);
			ScriptingAPI?.UnregisterConverter(HttpModule.CertificateConverter);
			_coreAPI = null;
			_instance = null;
		}

		private readonly HashSet<UnityWebRequest> _activeRequests = new();

		[NoxPublic(NoxAccess.Method)]
		public async UniTask<Texture2D> FetchTexture(string url, UnityWebRequest req = null, Action<float, ulong> progress = null, CancellationToken token = default) {
			if (string.IsNullOrEmpty(url))
				return null;

			var request = _activeRequests.FirstOrDefault(r => r.url == url);

			if (request == null) {
				request = RequestExtension.To(url);
				request.SetRequestHeader("Accept", "image/png, image/jpeg");
				request.downloadHandler = new DownloadHandlerTexture();
				_activeRequests.Add(request);
				request.HandleDownloadProgress(progress, token);
				await request.Send(token);
				_activeRequests.Remove(request);
			}
			else {
				request.HandleDownloadProgress(progress, token);
				await request.Wait(token);
			}

			return request.Ok()
				? (request.downloadHandler as DownloadHandlerTexture)?.texture
				: null;
		}

		[NoxPublic(NoxAccess.Method)]
		public async UniTask<IDownloadResult> DownloadFile(string url, IDownloadOptions options = null, CancellationToken token = default) {
			var hash     = options?.Hash;
			var progress = options?.Progress;

			if (string.IsNullOrEmpty(url) || !AssetHash.Has(hash)) {
				Logger.LogWarning("URL or hash is null or empty.", tag: "Network");
				return new DownloadResult(0, "URL or hash is null or empty.");
			}

			// The download never waits for an analysis: a 409 ANALYSIS_PENDING is reported through
			// the result, and the caller refetches the file status and retries when it can.
			return await DownloadFileOnce(url, hash, progress, token);
		}

		/// <summary>Single download attempt, verified against <paramref name="expected"/>.</summary>
		private async UniTask<IDownloadResult> DownloadFileOnce(
			string url,
			IAssetHash expected,
			Action<float, ulong> progress,
			CancellationToken token
		) {
			var tmp = Path.Combine(Application.temporaryCachePath, Guid.NewGuid().ToString());
			var request = _activeRequests.FirstOrDefault(r => r.url == url);

			if (request == null) {
				request = RequestExtension.To(url);
				request.downloadHandler = new DownloadHandlerFile(tmp);
				_activeRequests.Add(request);
				request.HandleDownloadProgress(progress, token);
				await request.Send(token);
				_activeRequests.Remove(request);
			}
			else {
				request.HandleDownloadProgress(progress, token);
				await request.Wait(token);
			}

			if (!request.Ok()) {
				var code = DownloadEnvelope.ReadCode(request, tmp, out var message);

				if (!string.Equals(code, AssetErrorCodes.AnalysisPending, StringComparison.OrdinalIgnoreCase))
					Logger.LogWarning(
						$"Failed to download file from {url} (HTTP {request.responseCode}"
						+ (string.IsNullOrEmpty(code) ? string.Empty : $", {code}")
						+ ").",
						tag: "Network"
					);

				if (File.Exists(tmp))
					File.Delete(tmp);

				return new DownloadResult(
					request.responseCode,
					message ?? request.error ?? $"HTTP {request.responseCode}",
					code
				);
			}

			// Le hash attendu vient du pipeline d'assets : "sha256:<hex>" ou "<type>-<hex>" (nom de
			// fichier de cache). Hashing.HashFile(path) rend un digest nu : comparer les deux textes
			// tels quels rate toujours, on compare donc les valeurs décodées.
			var actual = AssetHash.Parse(await Digest(tmp, expected));

			if (!AssetHash.Matches(expected, actual)) {
				Logger.LogWarning($"Hash mismatch for file downloaded from {url} (expected {expected}, got {actual}).", tag: "Network");
				if (File.Exists(tmp))
					File.Delete(tmp);
				return new DownloadResult(request.responseCode, $"Hash mismatch (expected {expected}, got {actual}).");
			}

			return new DownloadResult(tmp);
		}

		/// <summary>
		/// Digest of a downloaded file, computed with the declared algorithm, off the main thread so a
		/// gigabyte-scale bundle does not freeze the caller.
		/// </summary>
		private static async UniTask<string> Digest(string path, IAssetHash expected) {
			if (expected?.Type == null)
				return await Hashing.HashFileAsync(AssetHash.Sha256, path);

			try {
				return await Hashing.HashFileAsync(expected.Type, path);
			} catch (ArgumentException e) {
				// Algorithme que le client ne sait pas calculer : le digest par défaut reste comparable
				Logger.LogWarning($"Cannot hash with '{expected.Type}': {e.Message}", tag: "Network");
				return await Hashing.HashFileAsync(AssetHash.Sha256, path);
			}
		}
	}
}
