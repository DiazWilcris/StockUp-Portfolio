namespace StockUp.Contracts;

public static class LabProtocol
{
    public const string SessionHeader = "X-StockUp-Lab";
    public const string Device = "windows-lab";
    public const string AndroidDevice = "android-lab";
    public const string ReviewsPath = "/sync/reviews";
    public const string AuthPath = "/sync/auth";
    public const string CatalogPath = "/sync/catalog";
    public const string CatalogEditsPath = "/sync/catalog/edits";
    public const string CatalogReviewsPath = "/sync/catalog/reviews";
    public const string ConfirmedStockPath = "/sync/stock";
    public const string MovementsPath = "/sync/movements";
    public const string OnlineExitsPath = "/sync/exits";
}
