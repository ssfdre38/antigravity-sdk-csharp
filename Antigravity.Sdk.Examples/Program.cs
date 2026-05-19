using System;
using System.Threading;
using System.Threading.Tasks;
using Antigravity.Sdk.Core;
using Antigravity.Sdk.Tools;

namespace Antigravity.Sdk.Examples;

public class Program
{
    public static async Task Main(string[] args)
    {
        Console.OutputEncoding = System.Text.Encoding.UTF8;
        
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("==================================================");
        Console.WriteLine("        GOOGLE ANTIGRAVITY C# SDK DEMO            ");
        Console.WriteLine("==================================================");
        Console.ResetColor();

        // 1. Verify or prompt for API Key
        string? apiKey = Environment.GetEnvironmentVariable("GEMINI_API_KEY");
        if (string.IsNullOrEmpty(apiKey))
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine("Warning: GEMINI_API_KEY environment variable is not set.");
            Console.Write("Please enter your Gemini API Key: ");
            apiKey = Console.ReadLine();
            if (string.IsNullOrEmpty(apiKey))
            {
                Console.ForegroundColor = ConsoleColor.Red;
                Console.WriteLine("Error: Gemini API Key is required to run the localharness.");
                return;
            }
        }

        Console.WriteLine("\nInitializing Agent with custom tools and safety policies...");

        try
        {
            // 2. Instantiate the Agent using net10.0 async disposable scoping
            await using var agent = new AntigravityAgent
            {
                ApiKey = apiKey,
                ModelName = "gemini-3.5-flash",
                SystemInstructions = "You are a helpful C# assistant. You can use your custom tools to answer queries."
            };

            // 3. Register custom tools
            agent.RegisterTool(GetSystemStatus);
            agent.RegisterTool(CalculateTax);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine("Agent started successfully! Type 'exit' to quit.\n");
            Console.ResetColor();

            while (true)
            {
                Console.ForegroundColor = ConsoleColor.Blue;
                Console.Write("User > ");
                Console.ResetColor();
                string? input = Console.ReadLine();

                if (string.IsNullOrWhiteSpace(input) || input.Equals("exit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                Console.ForegroundColor = ConsoleColor.DarkGray;
                Console.WriteLine("Submitting query to Antigravity localharness...");
                Console.ResetColor();

                var response = await agent.ChatAsync(input);

                // Render the stream sequentially to prevent console print interleaving
                await foreach (var chunk in response)
                {
                    if (!string.IsNullOrEmpty(chunk.ThinkingDelta))
                    {
                        Console.ForegroundColor = ConsoleColor.DarkGray;
                        Console.Write(chunk.ThinkingDelta);
                    }
                    if (!string.IsNullOrEmpty(chunk.TextDelta))
                    {
                        Console.ForegroundColor = ConsoleColor.White;
                        Console.Write(chunk.TextDelta);
                    }
                }
                
                Console.ResetColor();
                Console.WriteLine("\n");
            }
        }
        catch (Exception ex)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.WriteLine($"\nAn error occurred: {ex.Message}");
            if (ex.InnerException != null)
            {
                Console.WriteLine($"Inner Exception: {ex.InnerException.Message}");
            }
            Console.ResetColor();
        }
    }

    [AntigravityTool(Description = "Gets the active status profile of the local computer server.")]
    public static string GetSystemStatus()
    {
        return $"OS: {Environment.OSVersion}, CPUs: {Environment.ProcessorCount}, ThreadPool Workers: {ThreadPool.ThreadCount}, LocalTime: {DateTime.Now:F}";
    }

    [AntigravityTool(Description = "Calculates simple regional sales tax based on price and a state code.")]
    public static double CalculateTax(
        [ToolParameter("The raw price of the item before tax.")] double price,
        [ToolParameter("The US state code, e.g. CA, NY, TX.")] string stateCode)
    {
        double rate = stateCode.ToUpper() switch
        {
            "CA" => 0.0825,
            "NY" => 0.08,
            "TX" => 0.0625,
            _ => 0.05
        };
        return Math.Round(price * rate, 2);
    }
}
