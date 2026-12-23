namespace FreeDmde;

public class FsEntry
{
    public string Path = "";
    public long Size;
    public bool IsDir, IsDeleted;
    public object? Tag;
}

public interface IFileSystem
{
    List<FsEntry> List();
    void Recover(FsEntry e, Stream output);
}
