using Android.App;
using Android.OS;
using Android.Widget;
using StockUp.App.Inventory;

namespace StockUp.MigrationProbe;

[Activity(Name = "local.stockup.migrationprobe.MigrationActivity", MainLauncher = true, Exported = true)]
public sealed class MigrationActivity : Activity
{
    protected override void OnCreate(Bundle? savedInstanceState)
    {
        base.OnCreate(savedInstanceState);
        var status = new TextView(this) { Text = "Ensayo local de migración de StockUp" };
        SetContentView(status);
        var action = Intent?.GetStringExtra("action");
        var run = Intent?.GetStringExtra("run");
        if (action is null || run is null || run.Length is < 1 or > 40 || !run.All(char.IsAsciiLetterOrDigit))
            return;

        var directory = Path.Combine(FilesDir!.AbsolutePath, "ensayos", run);
        _ = Task.Run(() =>
        {
            try
            {
                MigrationCrashScenario.Run(action, directory);
                RunOnUiThread(() => status.Text = "Paso de ensayo completado.");
            }
            catch (Exception exception)
            {
                MigrationCrashScenario.WriteResult(directory, "error", new { exception.Message });
                RunOnUiThread(() => status.Text = "El paso de ensayo encontró un error.");
            }
        });
    }
}