using NextShare.App;

[TestClass]
public sealed class MainWindowTests
{
    [TestMethod]
    public void MainWindowLoadsAndCloses()
    {
        Exception? startupError = null;
        var thread = new Thread(() =>
        {
            try
            {
                var window = new MainWindow();
                window.Close();
            }
            catch (Exception exception)
            {
                startupError = exception;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        Assert.IsTrue(thread.Join(TimeSpan.FromSeconds(10)), "Main window construction timed out.");
        Assert.IsNull(startupError);
    }
}
