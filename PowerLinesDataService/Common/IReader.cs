namespace PowerLinesDataService.Common;

public interface IReader
{
    List<string> Diagnostics { get; }
    IList<object> ReadToList(string filepath);
}
