namespace DockWarden.Core.Storage;

public static class FileCategories
{
    public const string Video = "Video", Audio = "Audio", Image = "Image", Archive = "Archive", DiskImage = "Disk image",
        Code = "Code", Document = "Document", Program = "Program", Data = "Data", System = "System", Other = "Other";

    public static readonly string[] All = [Video, Audio, Image, Archive, DiskImage, Program, Data, Document, Code, System, Other];

    private static readonly Dictionary<string, string> Map = Build();

    private static Dictionary<string, string> Build()
    {
        var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string cat, string exts) { foreach (var e in exts.Split(' ')) d["." + e] = cat; }
        Add(Video, "mp4 mkv avi mov wmv webm m4v flv mpg mpeg ts m2ts");
        Add(Audio, "mp3 wav flac aac ogg m4a wma opus");
        Add(Image, "jpg jpeg png gif bmp tif tiff webp heic raw cr2 nef psd svg ico");
        Add(Archive, "zip 7z rar gz tgz tar bz2 xz zst cab nupkg whl jar");
        Add(DiskImage, "vhdx vhd avhdx vmdk qcow2 iso img wim esd");
        Add(Program, "exe dll sys msi msix appx msp pdb so lib a node pyd");
        Add(Data, "db sqlite sqlite3 mdf ldf bak dat bin pack idx log etl evtx dmp mdmp parquet blob ldb");
        Add(Document, "pdf doc docx xls xlsx ppt pptx txt md rtf csv odt epub");
        Add(Code, "cs ts tsx js jsx mjs cjs json py java go rs c cpp h hpp html css scss xml yml yaml sql sh ps1 map");
        Add(System, "cat mui manifest inf ttf otf fon");
        return d;
    }

    public static string Of(string extension) =>
        extension.Length == 0 ? Other : Map.GetValueOrDefault(extension, Other);
}
