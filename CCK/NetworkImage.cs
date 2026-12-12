using System;
using System.Text.RegularExpressions;
using System.Threading;
using Cysharp.Threading.Tasks;
using Nox.CCK.Theme;
using Nox.CCK.Utils;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.UI;

namespace Nox.CCK.Network {

	/// <summary>
	/// Downloads an image from a URL and applies it to an <see cref="Image"/> or <see cref="RawImage"/>
	/// on the same GameObject. Dynamically appends <c>?size=N</c> to the URL based on the on-screen
	/// pixel size of the target component.
	/// </summary>
	[RequireComponent(typeof(RectTransform))]
	public class NetworkImage : MonoBehaviour {

		[SerializeField]
		[Tooltip("URL to the remote image (e.g. https://example.com/image.png).")]
		private string _url;

		[SerializeField]
		[Tooltip("Multiplier applied to the on-screen size before requesting (default 1 = exact pixels).")]
		private float _sizeMultiplier = 1f;

		[SerializeField]
		[Tooltip("Invoked when the image has been successfully loaded and applied.")]
		private UnityEvent<Texture2D> _onSuccess = new();

		[SerializeField]
		[Tooltip("Invoked when the image failed to load (empty URL, network error, invalid response...).")]
		private UnityEvent<string> _onError = new();

		private Image _image;
		private RawImage _rawImage;
		private RectTransform _rectTransform;
		private CancellationTokenSource _cts;
		private string _lastResolvedUrl;
		private string _attemptedUrl;
		private int _lastRequestedSize = -1;
		private int _attemptedSize = -1;
		private float _attemptedAt;
		private bool _loading;

		/// <summary>Delay before retrying a URL that already failed, so a layout loop cannot hammer the server.</summary>
		private const float RETRY_DELAY = 10f;

		// ------------------------------------------------------------------
		// Public API
		// ------------------------------------------------------------------

		/// <summary>Invoked when the image is successfully loaded. Parameter: the loaded texture.</summary>
		public UnityEvent<Texture2D> OnSuccess
			=> _onSuccess;

		/// <summary>Invoked when the image failed to load. Parameter: the error message.</summary>
		public UnityEvent<string> OnError
			=> _onError;

		/// <summary>Current URL.</summary>
		public string Url {
			get => _url;
			set {
				if (_url == value) return;
				_url = value;
				Refresh();
			}
		}

		/// <summary>Multiplier applied to the on-screen size.</summary>
		public float SizeMultiplier {
			get => _sizeMultiplier;
			set {
				// ReSharper disable once CompareOfFloatsByEqualityOperator
				if (_sizeMultiplier == value) return;
				_sizeMultiplier = value;
				Refresh();
			}
		}

		/// <summary>
		/// Largest size (in UI pixels) the caller can show, or 0 for no cap. A picture fitted with
		/// <c>cover</c> fills its whole band before the fit runs, so without a cap the request would
		/// follow the width of the item instead of the width really visible.
		/// </summary>
		public int MaxSize { get; set; }

		/// <summary>
		/// (Re-)download the image. Called automatically when <see cref="Url"/> or
		/// <see cref="SizeMultiplier"/> changes. Can also be called manually.
		/// </summary>
		public void Refresh()
			=> LoadAsync(forceReload: true).Forget();

		// ------------------------------------------------------------------
		// Unity Lifecycle
		// ------------------------------------------------------------------

		private void Awake() {
			_rectTransform = GetComponent<RectTransform>();
			_image = GetComponent<Image>();
			_rawImage = GetComponent<RawImage>();
		}

		private void OnEnable()
			=> LoadAsync().Forget();

		private void OnDisable() {
			CancelCurrent();
			ClearTexture();
			_attemptedUrl = null;
		}

		private void OnDestroy()
			=> CancelCurrent();

		/// <summary>
		/// The first load runs before the layout gave the rect its final size, so the texture is often the
		/// server default. When the rect is then laid out bigger, ask again for the size it really needs.
		/// Driven by the rect itself: no per-frame check.
		/// </summary>
		private void OnRectTransformDimensionsChange() {
			if (!isActiveAndEnabled || _loading || string.IsNullOrEmpty(_url))
				return;

			var size = CalculateTargetSize();

			if (size <= 0 || size <= Mathf.Max(_lastRequestedSize, _attemptedSize))
				return;

			LoadAsync().Forget();
		}

#if UNITY_EDITOR
		private string _prevUrl;
		private float _prevMultiplier;

		private void OnValidate() {
			// Auto-resolve component references in the editor
			if (!_rectTransform) _rectTransform = GetComponent<RectTransform>();
			if (!_image) _image = GetComponent<Image>();
			if (!_rawImage) _rawImage = GetComponent<RawImage>();

			// Force reload if URL or multiplier changed in editor
			if (_prevUrl != _url || !Mathf.Approximately(_prevMultiplier, _sizeMultiplier)) {
				_prevUrl = _url;
				_prevMultiplier = _sizeMultiplier;

				// Only reload if URL is not empty
				if (!string.IsNullOrEmpty(_url)) {
					Refresh();
				}
			}
		}

		private void OnDrawGizmos() {
			if (!_rectTransform) return;

			var size = CalculateTargetSize();
			if (size <= 0) return;

			// Draw label at the center of the RectTransform
			var style = new GUIStyle(GUI.skin.label) {
				alignment = TextAnchor.MiddleCenter,
				fontSize = 12,
				normal = { textColor = Color.cyan }
			};

			var center = _rectTransform.position;
			UnityEditor.Handles.Label(center, $"{size}px", style);
		}
#endif

		// ------------------------------------------------------------------
		// Core logic
		// ------------------------------------------------------------------

		private async UniTask LoadAsync(bool forceReload = false) {
			if (!isActiveAndEnabled) return;

			if (string.IsNullOrEmpty(_url)) {
				ClearTexture();
				_onError.Invoke("URL is empty");
				return;
			}

			if (_loading && !forceReload) return;

			_loading = true;

			CancelCurrent();
			_cts = new CancellationTokenSource();


			await UniTask.WaitForEndOfFrame(this, _cts.Token);

			if (_cts.IsCancellationRequested) return;

			try {
				var size = CalculateTargetSize();

				if (!forceReload && size > 0 && size <= Mathf.Max(_lastRequestedSize, _attemptedSize))
					return;

				var resolvedUrl = ResolveUrl(_url, size);

				if (!forceReload) {
					if (resolvedUrl == _lastResolvedUrl)
						return;

					if (resolvedUrl == _attemptedUrl && Time.unscaledTime - _attemptedAt < RETRY_DELAY)
						return;
				}

				_attemptedUrl = resolvedUrl;
				_attemptedSize = size;
				_attemptedAt = Time.unscaledTime;

				var request = RequestExtension.To(resolvedUrl);
				request.timeout = 15;
				request.SetRequestHeader("Accept", "image/png, image/jpeg");

				var data = await request.Fetch(_cts.Token);

				if (_cts.IsCancellationRequested) return;

				if (ApplyData(data)) {
					_lastResolvedUrl = resolvedUrl;
					_lastRequestedSize = size;
					return;
				}

				ClearTexture();
				_onError.Invoke($"Failed to load '{_url}'");
			} catch (OperationCanceledException) {
				// expected when cancelled
			} catch (Exception ex) {
				Debug.LogWarning($"[NetworkImage] Failed to load '{_url}': {ex.Message}", this);
				ClearTexture();
				_onError.Invoke(ex.Message);
			} finally {
				_loading = false;
			}
		}

		/// <summary>
		/// Resolves the final URL with a <c>?size=N</c> (or <c>&amp;size=N</c>) parameter.
		/// </summary>
		private string ResolveUrl(string baseUrl, int size) {
			if (string.IsNullOrEmpty(baseUrl) || size <= 0)
				return baseUrl;

			var cleaned = Regex.Replace(baseUrl, @"[?&]size=\d+", "");
			var separator = cleaned.Contains('?')
				? "&"
				: "?";
			return $"{cleaned}{separator}size={size}";
		}

		/// <summary>
		/// Calculates the pixel size needed based on the actual on-screen pixel dimensions
		/// of the target component. A picture fitted with <c>cover</c> is larger than the area it is
		/// shown in, so the smaller of the two boxes is used: asking for the cover rect would download
		/// a texture several times too big.
		/// </summary>
		private int CalculateTargetSize() {
			if (!_rectTransform) return -1;

			var canvas = _rectTransform.GetComponentInParent<Canvas>();
			if (!canvas) return -1;

			var scaleFactor = GetCanvasScaleFactor(canvas);
			var rectSize = _rectTransform.rect.size;

			if (_rectTransform.parent is RectTransform band) {
				var visible = band.rect.size;

				rectSize = new Vector2(
					Mathf.Min(Mathf.Abs(rectSize.x), Mathf.Abs(visible.x)),
					Mathf.Min(Mathf.Abs(rectSize.y), Mathf.Abs(visible.y))
				);
			}

			var pixelWidth = Mathf.Abs(rectSize.x * scaleFactor);
			var pixelHeight = Mathf.Abs(rectSize.y * scaleFactor);
			var maxPixels = Mathf.Max(pixelWidth, pixelHeight);

			if (MaxSize > 0)
				maxPixels = Mathf.Min(maxPixels, MaxSize);

			if (maxPixels <= 0f)
				return -1;

			var size = Mathf.CeilToInt(maxPixels * _sizeMultiplier * UiDensity.Multiplier);

			return Mathf.Clamp(size, 16, 4096);
		}

		/// <summary>
		/// Gets the scale factor that converts RectTransform units to screen pixels.
		/// Handles all Canvas render modes and Canvas Scaler configurations.
		/// </summary>
		private float GetCanvasScaleFactor(Canvas canvas) {
			if (canvas.renderMode == RenderMode.ScreenSpaceOverlay)
				return canvas.scaleFactor;

			var cam = canvas.worldCamera;
			if (!cam)
				return 1f;

			var corners = new Vector3[4];
			_rectTransform.GetWorldCorners(corners);

			var bl = RectTransformUtility.WorldToScreenPoint(cam, corners[0]);
			var tr = RectTransformUtility.WorldToScreenPoint(cam, corners[2]);

			var screenDist = Vector2.Distance(bl, tr);
			var worldDist = Vector3.Distance(corners[0], corners[2]);

			if (worldDist <= 0f)
				return 1f;
			return screenDist / worldDist;
		}

		/// <summary>Builds and applies the picture of a payload; false when the bytes are not an image.</summary>
		private bool ApplyData(byte[] data) {
			var texture = Build(data);

			if (!texture)
				return false;

			ApplyTexture(texture);
			_onSuccess.Invoke(texture);
			return true;
		}

		private static Texture2D Build(byte[] data) {
			if (data is not { Length: > 0 })
				return null;

			var texture = new Texture2D(2, 2, TextureFormat.RGBA32, false);

			if (texture.LoadImage(data)) {
				texture.wrapMode = TextureWrapMode.Clamp;
				return texture;
			}

			texture.Destroy();
			return null;
		}

		private void ApplyTexture(Texture2D texture) {
			if (_image) {
				Release(_image.sprite);

				_image.sprite = Sprite.Create(
					texture,
					new Rect(0, 0, texture.width, texture.height),
					new Vector2(0.5f, 0.5f)
				);
				_image.enabled = true;
				if (_rawImage)
					_rawImage.enabled = false;
			} else if (_rawImage) {
				_rawImage.texture = texture;
				_rawImage.enabled = true;
			}
		}

		/// <summary>Drops a sprite built from a payload, and the texture it owns.</summary>
		private static void Release(Sprite sprite) {
			if (!sprite)
				return;

			var texture = sprite.texture;

			sprite.Destroy();
			if (texture != null)
				texture.Destroy();
		}

		private void ClearTexture() {
			if (_image) {
				Release(_image.sprite);
				_image.sprite = null;
				_image.enabled = false;
			}
			if (_rawImage) {
				_rawImage.texture = null;
				_rawImage.enabled = false;
			}
			_lastResolvedUrl = null;
			_lastRequestedSize = -1;
			_attemptedSize = -1;
		}

		private void CancelCurrent() {
			if (_cts == null)
				return;
			_cts.Cancel();
			_cts.Dispose();
			_cts = null;
		}
	}
}
