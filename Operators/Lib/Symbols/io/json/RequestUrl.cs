using T3.Core.Utils;

namespace Lib.io.json;

[Guid("6535edc3-a4ed-46c7-ae71-d3974612b448")]
internal sealed class RequestUrl : Instance<RequestUrl>
{
    [Output(Guid = "664c217c-8c7e-4bc8-870e-409f6f67ad33")]
    public readonly Slot<string> Result = new();

    public RequestUrl()
    {
        Result.UpdateAction += Update;
    }

    private void Update(EvaluationContext context)
    {
        var wasTriggered = MathUtils.WasTriggered( TriggerRequest.GetValue(context), ref _triggered);
        var isUrlDirty = Url.DirtyFlag.IsDirty;
        var url = Url.GetValue(context);

        if(wasTriggered || isUrlDirty)
            Download2(url);
    }

    private bool _triggered;

    /** Shared client: one per trigger used to leak a socket pool (and run with no timeout). */
    private static readonly HttpClient HttpClient = new(new HttpClientHandler { UseDefaultCredentials = true })
                                                         {
                                                             Timeout = TimeSpan.FromSeconds(20),
                                                         };

    private async void Download2(string url)
    {
        try
        {
            using var request = new HttpRequestMessage
                                    {
                                        RequestUri = new Uri(url),
                                        Method = HttpMethod.Get,
                                    };
            var response = await HttpClient.SendAsync(request);
            Result.Value = await response.Content.ReadAsStringAsync();
            Result.DirtyFlag.Invalidate();
        }
        catch (Exception e)
        {
            Log.Warning("Download failed: " + e.Message);
        }
    }
        
    [Input(Guid = "8c7a6493-af56-4a03-a41f-796e30902cfd")]
    public readonly InputSlot<string> Url = new();
        
    [Input(Guid = "4DC9DEF5-958B-4A9C-8755-827BF4E5EAA6")]
    public readonly InputSlot<bool> TriggerRequest = new();
}