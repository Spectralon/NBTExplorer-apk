using System;
using Android.Content;
using NBTModel.Interop;

namespace NBTExplorer.Android
{
    // Реализация `INbtClipboardController` (фаза S8).
    //
    // ДВА ХРАНИЛИЩА, РАЗНЫЕ РОЛИ:
    //   * in-process буфер (`_data`) — ЕДИНСТВЕННЫЙ источник для чтения (`CopyFromClipboard`
    //     никогда не перечитывает систему, ТЗ фазы S8 п.3). Он живёт в статическом `Instance`,
    //     поэтому переживает пересоздание activity (поворот экрана, уничтожение процесса системой
    //     не трогается — процесс тот же).
    //   * системный `ClipboardManager` — только ДУБЛЬ (export): `ClipboardManager` умеет хранить
    //     текст, поэтому NBT-поток переносится строкой `NBTE-CLIP1:<base64>` (кодек —
    //     `NbtEditLogic.EncodeClip/TryDecodeClip`). Это даёт вставку между экземплярами приложения.
    //
    // ИМПОРТ ИЗ СИСТЕМЫ — ленивый и дешёвый: признак «этот же текст системного буфера уже
    // проверен» кэшируется (`_systemResolved` + `_systemSignature`), поэтому `ContainsData`
    // (у `TagListDataNode.CanPasteIntoNode` модель обращается к нему на каждое свойство —
    // report.md §6) не приводит к повторному разбору. Кэш сбрасывается в `OnResume` и после
    // собственной записи.
    //
    // ИМЯ клипа из чужого буфера может быть пустым — это нормально: модель сама даст «UNNAMED»
    // (`TagCompoundDataNode.PasteNode`, TagCompoundDataNode.cs:76-78).
    internal sealed class AndroidNbtClipboard : INbtClipboardController
    {
        // Единственный экземпляр: `NbtClipboardController.Initialize (Instance)` вызывается из
        // `MainActivity.OnCreate` (до первого открытия документа).
        public static readonly AndroidNbtClipboard Instance = new AndroidNbtClipboard ();

        private const string ClipLabel = "NBTExplorer tag";

        private NbtClipboardData _data;

        private string _systemSignature;
        private bool _systemResolved;

        private Context _appContext;

        private AndroidNbtClipboard () { }

        // ============================ INbtClipboardController ============================

        public bool ContainsData
        {
            get
            {
                if (_data != null)
                    return true;

                return TryImportFromSystem (false);
            }
        }

        public NbtClipboardData CopyFromClipboard ()
        {
            // Только in-process: системный буфер перечитывается исключительно импортом
            // (`OnResume` / `ContainsData`), иначе каждое обращение к `CanPasteIntoNode`
            // у TAG_List читало бы ClipboardManager (report.md §6).
            return _data;
        }

        public void CopyToClipboard (NbtClipboardData data)
        {
            _data = data;
            ExportToSystem (data);
        }

        // ============================ жизненный цикл ============================

        // Вызывается из `MainActivity.OnCreate` и `OnResume`: запоминает контекст приложения для
        // ClipboardManager и (в OnResume, когда своего буфера нет) пытается импортировать чужой
        // NBT-клип. Собственный буфер НЕ затирается.
        public void Attach (Context context, bool tryImport)
        {
            if (context != null) {
                Context app = null;

                try {
                    app = context.ApplicationContext;
                } catch (Exception) {
                    // нет ApplicationContext — держим переданный контекст
                }

                _appContext = app ?? context;
            }

            if (!tryImport)
                return;

            if (_data != null)
                return;

            _systemResolved = false;
            _systemSignature = null;

            TryImportFromSystem (true);
        }

        // ============================ системный буфер ============================

        private void ExportToSystem (NbtClipboardData data)
        {
            string encoded = NbtEditLogic.EncodeClip (data);

            if (encoded == null) {
                // пустой узел/TagNodeNull в системный буфер не пишутся (кодек отказывает)
                NbtProbeLog.Clipboard ("export", null, NameOf (data), TypeOf (data), "fail");
                return;
            }

            try {
                ClipboardManager manager = Manager ();

                if (manager == null) {
                    NbtProbeLog.Clipboard ("export", null, NameOf (data), TypeOf (data), "fail");
                    return;
                }

                manager.PrimaryClip = ClipData.NewPlainText (ClipLabel, encoded);

                // буфер только что записали сами — повторный импорт того же текста не нужен
                _systemSignature = encoded;
                _systemResolved = true;

                NbtProbeLog.Clipboard ("export", null, NameOf (data), TypeOf (data), "ok");
            } catch (Exception e) {
                NbtProbeLog.Failure ("clipboard-write", e.GetType ().Name + ": " + e.Message);
                NbtProbeLog.Clipboard ("export", null, NameOf (data), TypeOf (data), "fail");
            }
        }

        private bool TryImportFromSystem (bool logIt)
        {
            string text = ReadSystemText ();

            if (string.IsNullOrEmpty (text)) {
                if (logIt)
                    NbtProbeLog.Clipboard ("import", null, null, null, "empty");

                return false;
            }

            if (_systemResolved && text == _systemSignature)
                return false;

            NbtClipboardData data;
            if (!NbtEditLogic.TryDecodeClip (text, out data)) {
                _systemSignature = SignatureOf (text);
                _systemResolved = true;

                // логируем только заведомо «наши» битые клипы: чужой текст в буфере — обычное
                // дело, а не ошибка, и печатать NBTE-CLIP на каждую чужую строку не нужно
                if (logIt && text.StartsWith (NbtEditLogic.ClipPrefix, StringComparison.Ordinal))
                    NbtProbeLog.Clipboard ("import", null, null, null, "fail");

                return false;
            }

            _data = data;
            _systemSignature = SignatureOf (text);
            _systemResolved = true;

            if (logIt)
                NbtProbeLog.Clipboard ("import", null, NameOf (data), TypeOf (data), "ok");

            return true;
        }

        private string ReadSystemText ()
        {
            try {
                ClipboardManager manager = Manager ();
                if (manager == null)
                    return null;

                ClipData clip = manager.PrimaryClip;
                if (clip == null || clip.ItemCount == 0)
                    return null;

                ClipData.Item item = clip.GetItemAt (0);
                if (item == null)
                    return null;

                return item.Text;
            } catch (Exception e) {
                NbtProbeLog.Failure ("clipboard-read", e.GetType ().Name + ": " + e.Message);
                return null;
            }
        }

        private ClipboardManager Manager ()
        {
            Context context = _appContext;
            if (context == null)
                return null;

            return context.GetSystemService (Context.ClipboardService) as ClipboardManager;
        }

        // Кэш признака «уже проверяли»: полный текст держится только для разумных размеров,
        // иначе в буфере обмена могла бы остаться мегабайтная строка чужого приложения.
        private static string SignatureOf (string text)
        {
            if (text == null)
                return null;

            return (text.Length <= 65536) ? text : ("len:" + text.Length);
        }

        private static string NameOf (NbtClipboardData data)
        {
            if (data == null)
                return null;

            return data.Name;
        }

        private static string TypeOf (NbtClipboardData data)
        {
            if (data == null)
                return null;

            return NbtEditLogic.TagTypeName (data.Node);
        }
    }
}
