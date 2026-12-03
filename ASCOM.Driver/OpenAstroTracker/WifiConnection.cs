using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;

namespace ASCOM.OpenAstroTracker
{
	/// <summary>
	/// The mount's LX200 connection over Wi-Fi (TCP port 4030), with the same calls SharedResources uses on the
	/// serial port.
	/// </summary>
	public class WifiConnection
	{
		public const int Lx200Port = 4030;
		public const int DiscoveryPort = 4031;

		private readonly TcpClient _client;
		private readonly NetworkStream _stream;

		/// <summary>
		/// The host of a port setting that is an IP address or a host name with a dot: "192.168.1.50", "oat.local",
		/// or a discovered entry such as "192.168.1.50 (OAT)". Returns null for anything else, which is a serial
		/// port ("COM5", or a virtual port such as com0com's "CNCA0").
		/// </summary>
		public static string GetHost(string port)
		{
			var first = (port ?? "").Trim().Split(' ')[0];
			IPAddress address;
			return IPAddress.TryParse(first, out address) || first.Contains(".") ? first : null;
		}

		/// <summary>
		/// Finds mounts on the local network like OATControl does: broadcasts "skyfi:OAT?" to UDP port 4031, and each
		/// mount replies "skyfi:&lt;name&gt;@&lt;ip&gt;". Calls <paramref name="found"/> with entries such as
		/// "192.168.1.50 (OAT)", on a worker thread, for <paramref name="milliseconds"/>.
		/// </summary>
		public static void Discover(Action<string> found, int milliseconds)
		{
			var thread = new Thread(() =>
			{
				UdpClient udp = null;
				try
				{
					udp = new UdpClient();
					udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
					udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
					udp.EnableBroadcast = true;
					var request = Encoding.ASCII.GetBytes("skyfi:OAT?");
					udp.Send(request, request.Length, new IPEndPoint(IPAddress.Broadcast, DiscoveryPort));

					var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
					while (DateTime.UtcNow < until)
					{
						udp.Client.ReceiveTimeout = Math.Max(1, (int)(until - DateTime.UtcNow).TotalMilliseconds);
						var from = new IPEndPoint(IPAddress.Any, 0);
						byte[] data;
						try
						{
							data = udp.Receive(ref from);
						}
						catch (SocketException)
						{
							break; // timed out
						}

						// Our own broadcast comes back too; only replies have the three parts.
						var parts = Encoding.UTF8.GetString(data).Split(new[] { ':', '@' }, StringSplitOptions.RemoveEmptyEntries);
						IPAddress address;
						if (parts.Length == 3 && parts[0] == "skyfi" && IPAddress.TryParse(parts[2].Trim(), out address))
						{
							try
							{
								found($"{address} ({parts[1]})");
							}
							catch (Exception)
							{
								break; // the dialog was closed
							}
						}
					}
				}
				catch (Exception ex)
				{
					SharedResources.LogMessageCallback(SharedResources.LoggingFlags.Setup, "Wi-Fi discovery failed: " + ex.Message);
				}
				finally
				{
					udp?.Close();
				}
			});
			thread.IsBackground = true;
			thread.Start();
		}

		/// <summary>Connects to the mount. Throws a SocketException if it can't.</summary>
		public WifiConnection(string host, int receiveTimeoutMs)
		{
			_client = new TcpClient();
			var connect = _client.BeginConnect(host, Lx200Port, null, null);
			if (!connect.AsyncWaitHandle.WaitOne(5000))
			{
				_client.Close();
				throw new SocketException((int)SocketError.TimedOut);
			}

			_client.EndConnect(connect);
			_client.NoDelay = true;

			// Without keepalive a lost link only shows as read timeouts. On, after 5 s idle, probing every 1 s.
			var keepAlive = new byte[12];
			BitConverter.GetBytes(1).CopyTo(keepAlive, 0);
			BitConverter.GetBytes(5000).CopyTo(keepAlive, 4);
			BitConverter.GetBytes(1000).CopyTo(keepAlive, 8);
			_client.Client.IOControl(IOControlCode.KeepAliveValues, keepAlive, null);
			_client.ReceiveTimeout = receiveTimeoutMs;
			_client.SendTimeout = receiveTimeoutMs;
			_stream = _client.GetStream();
		}

		public void ClearBuffers()
		{
			var buffer = new byte[256];
			while (_stream.DataAvailable)
			{
				_stream.Read(buffer, 0, buffer.Length);
			}
		}

		public void Transmit(string message)
		{
			var bytes = Encoding.ASCII.GetBytes(message);
			_stream.Write(bytes, 0, bytes.Length);
		}

		public string ReceiveCounted(int count)
		{
			var reply = new StringBuilder();
			while (reply.Length < count)
			{
				reply.Append((char)ReadByte());
			}

			return reply.ToString();
		}

		/// <summary>Drops a '#' that follows a digit reply, also when it arrives a moment later.</summary>
		public void DiscardTrailingHash()
		{
			var next = new byte[1];
			if (_client.Client.Poll(50000, SelectMode.SelectRead) && _client.Client.Receive(next, 0, 1, SocketFlags.Peek) == 1 && next[0] == '#')
			{
				_client.Client.Receive(next, 0, 1, SocketFlags.None);
			}
		}

		/// <summary>Reads up to and including the terminator, like ASCOM.Utilities.Serial.ReceiveTerminated.</summary>
		public string ReceiveTerminated(string terminator)
		{
			var reply = new StringBuilder();
			while (!reply.ToString().EndsWith(terminator))
			{
				reply.Append((char)ReadByte());
			}

			return reply.ToString();
		}

		private int ReadByte()
		{
			int value;
			try
			{
				value = _stream.ReadByte();
			}
			catch (IOException ex) when ((ex.InnerException as SocketException)?.SocketErrorCode == SocketError.TimedOut)
			{
				// Like the serial port: a missing reply is a timeout, not a lost connection.
				throw new TimeoutException("No reply from the mount over Wi-Fi.", ex);
			}

			if (value < 0)
			{
				throw new IOException("The mount closed the Wi-Fi connection.");
			}

			return value;
		}

		public void Close()
		{
			_stream?.Close();
			_client.Close();
		}
	}
}
