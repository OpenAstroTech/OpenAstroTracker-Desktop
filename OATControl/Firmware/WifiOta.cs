using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace OATControl.Firmware
{
	/// <summary>The reply to :XGOTA#, for example "app1,PENDING_VERIFY,1".</summary>
	public class OtaState
	{
		public string Slot { get; set; }
		public string State { get; set; }
		public bool EndpointRunning { get; set; }

		/// <summary>Returns null for anything else, such as "UNSUPPORTED" or no reply from older firmware.</summary>
		public static OtaState Parse(string reply)
		{
			var parts = (reply ?? "").Split(',');
			if (parts.Length != 3 || parts[0].Length == 0 || parts[1].Length == 0 || (parts[2] != "0" && parts[2] != "1"))
			{
				return null;
			}

			return new OtaState { Slot = parts[0], State = parts[1], EndpointRunning = parts[2] == "1" };
		}

		public override string ToString() => $"{Slot},{State},{(EndpointRunning ? 1 : 0)}";
	}

	/// <summary>
	/// Flashes an ESP32 over Wi-Fi with the firmware's OTA endpoint (firmware PR #336): POST firmware.bin to
	/// http://&lt;ip&gt;:3232/ota with the X-OTA-Password header, then confirm the trial image with :XSOTA# over the
	/// Wi-Fi LX200 port.
	/// </summary>
	public static class WifiOta
	{
		public const int OtaPort = 3232;
		public const int Lx200Port = 4030;
		public const string AccessPointAddress = "192.168.1.1"; // the firmware's address in access point mode

		private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(3);

		// The mount is on the local network: a system proxy would only get in the way.
		private static readonly HttpClient HttpClient = new HttpClient(new HttpClientHandler { UseProxy = false }) { Timeout = TimeSpan.FromMinutes(3) };

		/// <summary>
		/// Returns the WIFI_OTA_PASSWORD of a configuration that sets WIFI_OTA_ENABLED to 1, otherwise null.
		/// </summary>
		public static string GetPassword(string configuration)
		{
			configuration = configuration ?? "";
			if (!Regex.IsMatch(configuration, @"^[ \t]*#define[ \t]+WIFI_OTA_ENABLED[ \t]+1\b", RegexOptions.Multiline))
			{
				return null;
			}

			var match = Regex.Match(configuration, @"^[ \t]*#define[ \t]+WIFI_OTA_PASSWORD[ \t]+""((?:[^""\\\r\n]|\\.)*)""", RegexOptions.Multiline);
			if (!match.Success || match.Groups[1].Value.Length == 0)
			{
				return null;
			}

			return Regex.Replace(match.Groups[1].Value, @"\\(.)", "$1"); // C escapes such as \" and \\
		}

		/// <summary>The mount's fixed address if the configuration uses access point mode only, otherwise null.</summary>
		public static string AddressFromConfiguration(string configuration)
		{
			return Regex.IsMatch(configuration ?? "", @"^[ \t]*#define[ \t]+WIFI_MODE[ \t]+WIFI_MODE_AP_ONLY\b", RegexOptions.Multiline) ? AccessPointAddress : null;
		}

		/// <summary>
		/// Sends one LX200 command to the Wi-Fi port and returns the reply without its '#', or null if the mount
		/// accepted the connection but did not reply. Throws if no connection can be made.
		/// </summary>
		public static async Task<string> SendCommandAsync(string host, string command, CancellationToken token)
		{
			using (var client = new TcpClient())
			{
				var connect = client.ConnectAsync(host, Lx200Port);
				if (await Task.WhenAny(connect, Task.Delay(CommandTimeout, token)).ConfigureAwait(false) != connect)
				{
					token.ThrowIfCancellationRequested();
					throw new TimeoutException($"no connection to {host}:{Lx200Port}");
				}

				await connect.ConfigureAwait(false);
				var stream = client.GetStream();
				var bytes = Encoding.ASCII.GetBytes(command);
				await stream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);

				var reply = new StringBuilder();
				var buffer = new byte[256];
				var deadline = Task.Delay(CommandTimeout, token);
				while (true)
				{
					var read = stream.ReadAsync(buffer, 0, buffer.Length, token);
					if (await Task.WhenAny(read, deadline).ConfigureAwait(false) != read)
					{
						token.ThrowIfCancellationRequested();
						return null;
					}

					var count = await read.ConfigureAwait(false);
					if (count == 0)
					{
						return null;
					}

					var text = Encoding.ASCII.GetString(buffer, 0, count);
					var hash = text.IndexOf('#');
					if (hash >= 0)
					{
						return reply.Append(text, 0, hash).ToString();
					}

					reply.Append(text);
				}
			}
		}

		/// <summary>
		/// Uploads the firmware image, reporting the part sent (0 to 1) to <paramref name="progress"/>. Returns null on
		/// success, otherwise the mount's error.
		/// </summary>
		public static async Task<string> UploadAsync(string host, string password, string binPath, CancellationToken token, IProgress<double> progress = null)
		{
			return await PostAsync(host, password, File.ReadAllBytes(binPath), token, progress).ConfigureAwait(false);
		}

		/// <summary>
		/// Checks the password and the motors without changing anything: the firmware checks the password first (401),
		/// then refuses while any motor runs, tracking included (409), then refuses an empty image (400). A refusal
		/// during a real upload is hard to see, because the firmware closes the connection while the image is still
		/// being sent. Returns null if the mount would take an update (it refuses only the empty image, 400), otherwise
		/// the error, for example 401 or 409.
		/// </summary>
		public static async Task<string> CheckPasswordAsync(string host, string password, CancellationToken token)
		{
			// The shared client waits minutes for an upload; an empty POST answers at once or not at all.
			using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(token))
			{
				timeout.CancelAfter(TimeSpan.FromSeconds(10));
				var error = await PostAsync(host, password, new byte[0], timeout.Token).ConfigureAwait(false);
				return error != null && !error.StartsWith("400") ? error : null;
			}
		}

		private static async Task<string> PostAsync(string host, string password, byte[] image, CancellationToken token, IProgress<double> progress = null)
		{
			using (var request = new HttpRequestMessage(HttpMethod.Post, $"http://{host}:{OtaPort}/ota"))
			{
				request.Headers.ExpectContinue = false; // the firmware's HTTP server doesn't answer "100 Continue"
				// The firmware closes the connection after a refusal; a reused connection then fails at once.
				request.Headers.ConnectionClose = true;
				request.Headers.TryAddWithoutValidation("X-OTA-Password", password);
				// Small chunks, so the progress follows what goes onto the network. Seekable, so Content-Length is sent.
				request.Content = new StreamContent(new ProgressStream(image, progress), 4096);
				request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				using (var response = await HttpClient.SendAsync(request, token).ConfigureAwait(false))
				{
					var body = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
					return response.IsSuccessStatusCode ? null : $"{(int)response.StatusCode} {response.ReasonPhrase}: {body}";
				}
			}
		}

		/// <summary>A read-only stream over the image that reports how much of it has been read (sent).</summary>
		private class ProgressStream : MemoryStream
		{
			private readonly IProgress<double> _progress;

			public ProgressStream(byte[] data, IProgress<double> progress) : base(data, false)
			{
				_progress = progress;
			}

			public override int Read(byte[] buffer, int offset, int count)
			{
				var read = base.Read(buffer, offset, count);
				if (Length > 0)
				{
					_progress?.Report((double)Position / Length);
				}

				return read;
			}
		}
	}
}
