using System;
using System.Text;
using System.Threading.Tasks;
using KerkenezMail.Services;

namespace KerkenezMail.Cli
{
    internal static class Program
    {
        public static async Task<int> Main(string[] args)
        {
            Console.InputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

            if (args.Length == 0 ||
                args[0].Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("help", StringComparison.OrdinalIgnoreCase))
            {
                CliCommandHandler.PrintHelp();
                return 0;
            }

            if (args[0].Equals("--version", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("-v", StringComparison.OrdinalIgnoreCase) ||
                args[0].Equals("version", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(ConfigService.GetCurrentVersion());
                return 0;
            }

            if (args[0].Equals("mcp", StringComparison.OrdinalIgnoreCase))
            {
                var agentService = KmailAgentService.CreateDefault();
                var server = new McpServer(agentService);
                return await server.RunAsync();
            }

            var handler = new CliCommandHandler(KmailAgentService.CreateDefault());
            return await handler.ExecuteAsync(args);
        }
    }
}
