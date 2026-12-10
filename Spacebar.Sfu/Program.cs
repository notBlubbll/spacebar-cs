// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Runtime.InteropServices;
using Spacebar.Server;

return await SfuProgram.MainAsync(args);

namespace Spacebar.Server
{
    public static class SfuProgram
    {
        public static async Task<int> MainAsync(string[] args)
        {
            SfuOptions options;
            bool selfTest;
            string? error;
            try
            {
                (options, selfTest, error) = SfuCommandLine.Parse(args);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(e.Message);
                return 2;
            }
            if (error is not null)
            {
                Console.Error.WriteLine(error);
                return 2;
            }
            if (selfTest) return await SfuIpcSelfTest.RunAsync();

            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            PosixSignalRegistration? sigTerm = null;
            try { sigTerm = PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; cts.Cancel(); }); }
            catch (PlatformNotSupportedException) { /* Ctrl+C still works */ }

            await using var engine = new SfuEngine(options);
            await using var server = new SfuIpcServer(options, engine);
            try
            {
                await server.RunAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                sigTerm?.Dispose();
            }
            return 0;
        }
    }

    public static class SfuCommandLine
    {
        public static (SfuOptions Options, bool SelfTest, string? Error) Parse(string[] args)
        {
            string? ipc = null;
            string? pipe = null;
            string publicIp = "";
            var portMin = 50000;
            var portMax = 50100;
            string? cert = null;
            string? certPassword = null;
            IReadOnlySet<SfuRoomType> roomTypes = new HashSet<SfuRoomType>(Enum.GetValues<SfuRoomType>());
            var selfTest = false;
            var testHooks = false;

            for (var i = 0; i < args.Length; i++)
            {
                string Next()
                {
                    if (i + 1 >= args.Length) throw new ArgumentException($"missing value for {args[i]}");
                    return args[++i];
                }

                switch (args[i])
                {
                    case "--ipc": ipc = Next(); break;
                    case "--pipe": pipe = Next(); break;
                    case "--public-ip": publicIp = Next(); break;
                    case "--port-min": portMin = int.Parse(Next()); break;
                    case "--port-max": portMax = int.Parse(Next()); break;
                    case "--cert": cert = Next(); break;
                    case "--cert-password": certPassword = Next(); break;
                    case "--room-types":
                        roomTypes = Next().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(ParseRoomType).ToHashSet();
                        break;
                    case "--self-test": selfTest = true; break;
                    case "--test-hooks": testHooks = true; break;
                    case "--help" or "-h":
                        return (new SfuOptions(), false, Help);
                    default:
                        return (new SfuOptions(), false, $"unknown argument: {args[i]}");
                }
            }

            if (portMin > portMax) return (new SfuOptions(), false, "--port-min must be <= --port-max");
            if (portMin <= 0 || portMax > 65535) return (new SfuOptions(), false, "port range must be within 1..65535");

            var transport = pipe is not null
                ? SfuIpcTransport.WindowsNamedPipe
                : ipc is not null && ipc.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase)
                    ? SfuIpcTransport.WindowsNamedPipe
                    : ipc is not null
                        ? SfuIpcTransport.UnixSocket
                        : OperatingSystem.IsWindows() ? SfuIpcTransport.WindowsNamedPipe : SfuIpcTransport.UnixSocket;

            var path = pipe ?? ipc ?? (transport == SfuIpcTransport.WindowsNamedPipe ? "sfu-ipc" : "/tmp/sfu-ipc.sock");

            return (new SfuOptions
            {
                PublicIp = publicIp,
                PortMin = portMin,
                PortMax = portMax,
                IpcTransport = transport,
                IpcPath = path,
                CertificatePath = cert,
                CertificatePassword = certPassword,
                AllowedRoomTypes = roomTypes,
                TestHooks = testHooks,
                Log = message => Console.WriteLine(message),
            }, selfTest, null);
        }

        private static SfuRoomType ParseRoomType(string value) => value.ToLowerInvariant() switch
        {
            "guild-voice" or "guildvoice" or "guild" => SfuRoomType.GuildVoice,
            "dm-voice" or "dmvoice" or "dm" => SfuRoomType.DmVoice,
            "stream" => SfuRoomType.Stream,
            _ => throw new ArgumentException($"unknown room type: {value}"),
        };

        public const string Help =
            "Spacebar.Sfu options:\n" +
            "  --ipc <unix-socket-path>   AF_UNIX socket path (or \\\\.\\pipe\\name)\n" +
            "  --pipe <name>             Windows named pipe name\n" +
            "  --public-ip <ip>          Address advertised in SDP candidates\n" +
            "  --port-min/--port-max     UDP port range (default 50000-50100)\n" +
            "  --cert <pfx>              PKCS#12 DTLS certificate\n" +
            "  --cert-password <pwd>     Certificate password\n" +
            "  --room-types <list>       guild-voice,dm-voice,stream\n" +
            "  --self-test               Run the in-process IPC test and exit\n" +
            "  --test-hooks              Enable diagnostic IPC ops (drop, stats)";
    }
}
