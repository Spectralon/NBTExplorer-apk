namespace Android.Util
{
    // Заглушка фреймворковой привязки: production-код `NbtExplorer.Android\NbtProbeLog.cs` вызывает
    // `Android.Util.Log.Info`. В net8.0-консоли Mono.Android нет, поэтому тип подставляем сами;
    // формат самих строк остаётся production-ным — печатается ровно то, что сформировал NbtProbeLog.
    public static class Log
    {
        public static int Info (string tag, string message)
        {
            System.Console.WriteLine (message);
            return 0;
        }
    }
}
