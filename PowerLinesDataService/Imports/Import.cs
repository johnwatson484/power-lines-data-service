using Newtonsoft.Json.Linq;
using PowerLinesDataService.Common;
using PowerLinesDataService.Models;
using PowerLinesMessaging;

namespace PowerLinesDataService.Imports;

public abstract class Import
{
    protected string source;
    protected IFile file;
    protected IConnection connection;
    protected ISender sender;
    private ISender statusSender;
    protected string queueName;

    protected Import(string source, IFile file, IConnection connection, string queueName)
    {
        this.source = source;
        this.file = file;
        this.connection = connection;
        this.queueName = queueName;
        CreateSender();
    }

    protected virtual void CreateSender()
    {
        var options = new SenderOptions
        {
            Name = queueName,
            QueueType = QueueType.ExchangeFanout,
            QueueName = queueName
        };

        sender = connection.CreateSenderChannel(options);
    }

    protected virtual ISender CreateStatusSender() => connection.CreateSenderChannel(new SenderOptions
    {
        Name = queueName + "-imports", QueueType = QueueType.ExchangeFanout, QueueName = "imports"
    });

    public virtual async Task Load(string[] args)
    {
        try
        {
            using (HttpClient httpClient = new())
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, source);
                using var response = await GetResponse(httpClient, request);
                using Stream contentStream = await response.Content.ReadAsStreamAsync(),
                stream = new FileStream(file.Filepath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, true);
                await contentStream.CopyToAsync(stream);
            }
            SendSource(file.ReadFileToList(), source);
        }
        catch (Exception ex)
        {
            Console.WriteLine("Error importing: {0}", ex);
            throw;
        }
        finally
        {
            file.DeleteFileIfExists();
        }

        Console.WriteLine("Import complete");
    }

    protected static async Task<HttpResponseMessage> GetResponse(HttpClient client, HttpRequestMessage request)
    {
        var response = await client.SendAsync(request);
        try
        {
            response.EnsureSuccessStatusCode();
            return response;
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    protected void SendSource(IList<object> items, string url)
    {
        var unique = new Dictionary<string, SourceRecord>();
        var conflicts = new List<string>();
        foreach (var item in items.Cast<SourceRecord>())
        {
            SourceIdentity.Attach(item, url);
            if (unique.TryAdd(item.SourceMatchId, item)) continue;
            var first = unique[item.SourceMatchId];
            // Compare the entire outgoing record, including every price family and provenance.
            if (!JToken.DeepEquals(JToken.FromObject(first), JToken.FromObject(item)))
                conflicts.Add($"{Describe(first)} vs {Describe(item)} (source ID {item.SourceMatchId})");
        }

        var sourceRows = items.Count + file.RejectedRows;
        if (conflicts.Count > 0)
            throw new InvalidOperationException($"Conflicting matches in {url}: {string.Join("; ", conflicts)}. Source rows={sourceRows}, rejected={sourceRows}, published=0");

        var records = unique.Values.Cast<object>().ToList();
        SendToQueue(records);
        statusSender ??= CreateStatusSender();
        foreach (var group in unique.Values.GroupBy(x => new { x.SourceSeason, x.SourceFileHash, Division = x is Result result ? result.Division : ((Fixture)x).Division }))
        {
            var division = group.Key.Division;
            statusSender.SendMessage(new ImportStatus { SourceUrl = url, Division = division, SourceSeason = group.Key.SourceSeason, SourceFileHash = group.Key.SourceFileHash, RowCount = group.Count(), CompletedAt = DateTime.UtcNow });
        }
        Console.WriteLine($"Published {DateTime.UtcNow:O}: {url}, source rows={sourceRows}, duplicates={items.Count - records.Count}, rejected={file.RejectedRows}, published={records.Count}");
    }

    static string Describe(SourceRecord item) => item switch
    {
        Result r => $"{r.Division} {r.Date:yyyy-MM-dd} {r.HomeTeam} v {r.AwayTeam} {r.FullTimeHomeGoals}-{r.FullTimeAwayGoals}",
        Fixture f => $"{f.Division} {f.Date:yyyy-MM-dd HH:mm} {f.HomeTeam} v {f.AwayTeam}",
        _ => throw new ArgumentException("Unsupported source record")
    };

    public virtual void SendToQueue(IList<object> items)
    {
        foreach (var item in items)
        {
            sender.SendMessage(item);
        }
    }
}
