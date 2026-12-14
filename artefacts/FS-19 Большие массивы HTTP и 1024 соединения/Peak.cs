using System.Diagnostics;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

static class Peak
{
    internal static async Task Run()
    {
        using var child = Process.Start(new ProcessStartInfo("dotnet")
        {
            ArgumentList = { typeof(Peak).Assembly.Location, "--server" },
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true
        });
        try
        {
            var uri = new Uri(await child.StandardOutput.ReadLineAsync());
            using var http = new HttpClient { BaseAddress = uri };
            await http.GetAsync("/api/v1/filestorage/exists?id=" + new string('b', 40));
            var data = new byte[16*1024*1024];
            new Random(19).NextBytes(data);
            string hash = Convert.ToHexString(SHA256.HashData(data));
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int sent = 0;
            async Task Upload(int i)
            {
                using var client = new TcpClient();
                await client.ConnectAsync(uri.Host, uri.Port);
                using var stream = client.GetStream();
                string request = $"POST /api/v1/filestorage/save-binary?id={i:X40} HTTP/1.1\r\nHost: {uri.Authority}\r\nContent-Type: application/octet-stream\r\nX-File-SHA256: {hash}\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
                await stream.WriteAsync(data.AsMemory(0, data.Length - 1));
                Interlocked.Increment(ref sent);
                await resume.Task;
                await stream.WriteAsync(data.AsMemory(data.Length - 1));
                using var reader = new StreamReader(stream);
                if (!(await reader.ReadLineAsync()).Contains(" 200 ")) throw new IOException("Upload failed");
            }
            Console.WriteLine("phase,live,private,peak_working_set");
            async Task Sample(string phase)
            {
                await child.StandardInput.WriteLineAsync("sample");
                var values = await child.StandardOutput.ReadLineAsync();
                child.Refresh();
                Console.WriteLine($"{phase},{values},{child.PeakWorkingSet64}");
            }
            await Sample("start");
            var workers = Task.WhenAll(Enumerable.Range(1,4).Select(Upload));
            using var timeout = new CancellationTokenSource(30000);
            while (sent < 4) await Task.Delay(20, timeout.Token);
            await Task.Delay(300);
            await Sample("held");
            resume.SetResult();
            await workers.WaitAsync(timeout.Token);
            await Sample("end");
        }
        finally
        {
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            if (child.ExitCode != 0) throw new Exception("Server failed");
        }
    }
}
