namespace DemoMVC.Models;

public enum StudentExcelImportMode
{
    Append,
    Overwrite
}

public sealed class StudentExcelImportPreview
{
    public string Mode { get; init; } = string.Empty;
    public int TotalRows { get; init; }
    public int ValidRows { get; init; }
    public int ErrorRows { get; init; }
    public bool CanImport => TotalRows > 0 && ErrorRows == 0;
    public IReadOnlyList<StudentExcelPreviewRow> Rows { get; init; }
        = Array.Empty<StudentExcelPreviewRow>();
}

public sealed class StudentExcelPreviewRow
{
    public int RowNumber { get; init; }
    public string StudentCode { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string EnrollmentYear { get; init; } = string.Empty;
    public string TrainingSystem { get; init; } = string.Empty;
    public string MajorCode { get; init; } = string.Empty;
    public string DateOfBirth { get; init; } = string.Empty;
    public string Address { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string Operation { get; init; } = string.Empty;
    public IReadOnlyList<string> Errors { get; init; } = Array.Empty<string>();
}

public sealed class StudentExcelImportResult
{
    public bool Applied { get; init; }
    public int AddedRows { get; init; }
    public int UpdatedRows { get; init; }
    public StudentExcelImportPreview Preview { get; init; } = new();
}
