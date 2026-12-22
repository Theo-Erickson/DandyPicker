using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DandyPicker
{
    // Opening claude:// links. When the user turns it on, DandyPicker registers itself (for this user
    // only) as an app that can open them, and is then started with "--link <url>" for each one. A second
    // DandyPicker hands its link to the one already open through a named pipe. This file is shared;
    // registering is in Links.Windows.cs or Links.Linux.cs.
    static partial class Links
    {
        public const string Scheme = "claude";
        const string App = "DandyPicker";
        const string Switch = "--link";
        const int MaxLength = 16000;

        static string PipeName { get { return App + ".Link." + PipeScope; } }

        // ---------- checking a link ----------

        // The link if it's safe to pass on, or null. Any website can send one, and it ends up on
        // Claude's command line: a quote, backslash or space could add switches there, and a real
        // URL has those percent-encoded.
        public static string Clean(string text)
        {
            text = (text ?? "").Trim();
            if (text.Length > MaxLength || !text.StartsWith(Scheme + "://", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (char c in text)
                if (c <= ' ' || c > '~' || c == '"' || c == '\\') return null;
            return text;
        }

        // The link DandyPicker was started with, or null. Exactly "--link <url>": anything more
        // means the URL broke out of its quotes.
        public static string FromArgs(string[] args)
        {
            return args.Length == 2 && args[0] == Switch ? Clean(args[1]) : null;
        }

        public static bool IsLinkStart(string[] args) { return args.Length > 0 && args[0] == Switch; }

        // ---------- handing a link to the DandyPicker that's open ----------

        public static bool SendToOpen(string link)
        {
            try
            {
                using (var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly))
                {
                    pipe.Connect(5000);
                    var bytes = Encoding.UTF8.GetBytes(link);
                    pipe.Write(bytes, 0, bytes.Length);
                }
                return true;
            }
            catch { return false; }
        }

        // Calls 'got' (on a background thread) with each link another DandyPicker sends.
        public static void Listen(Action<string> got, CancellationToken stop)
        {
            Task.Run(async () =>
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using (var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
                        {
                            await pipe.WaitForConnectionAsync(stop);
                            using (var limit = CancellationTokenSource.CreateLinkedTokenSource(stop))
                            {
                                limit.CancelAfter(3000);
                                var buffer = new byte[MaxLength + 1];
                                int length = 0, n;
                                while (length < buffer.Length && (n = await pipe.ReadAsync(buffer.AsMemory(length), limit.Token)) > 0) length += n;
                                string link = Clean(Encoding.UTF8.GetString(buffer, 0, length));
                                if (link != null) got(link);
                            }
                        }
                    }
                    catch (OperationCanceledException) { }
                    catch { try { await Task.Delay(500, stop); } catch { } }
                }
            });
        }
    }
}
