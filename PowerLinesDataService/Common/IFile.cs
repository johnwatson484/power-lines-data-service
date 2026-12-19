namespace PowerLinesDataService.Common;

public interface IFile
{
    int RejectedRows { get; }
    string Filepath { get; }

    void DeleteFileIfExists();

    IList<object> ReadFileToList();

}
