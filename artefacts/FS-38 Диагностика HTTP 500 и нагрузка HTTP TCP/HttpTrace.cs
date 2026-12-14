using System.Diagnostics;

// Only synthetic data from this stand. Do not enable this on real uploads.
sealed class HttpTrace : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object>>
{
    public void OnCompleted() { }
    public void OnError(Exception error) => Console.Error.WriteLine(error);
    public void OnNext(DiagnosticListener source)
    {
        if (source.Name == "HttpHandlerDiagnosticListener")
            source.Subscribe(this, name => name == "System.Net.Http.HttpRequestOut.Stop");
    }

    public void OnNext(KeyValuePair<string, object> evt)
    {
        if (evt.Value?.GetType().GetProperty("Response")?.GetValue(evt.Value) is HttpResponseMessage response &&
            (int)response.StatusCode >= 400)
            Console.Error.WriteLine($"{response.RequestMessage?.RequestUri} {response}");
    }
}
