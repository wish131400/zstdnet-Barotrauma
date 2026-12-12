#if CLIENT
namespace ZstdNet;

internal sealed record OverlayText(
    string Raw, string Processed, string Saved, string Upload, string Download, string Total,
    string Offline, string Sampling, string Both, string ReceiveOnly, string Inactive, string PeerToPeer,
    string Timing)
{
    // Keys match the language identifiers in the game's content packages.
    private static readonly Dictionary<string, OverlayText> Languages = new(StringComparer.OrdinalIgnoreCase)
    {
        ["English"] = new(
            "Raw", "Processed", "Saved", "Upload", "Download", "Total",
            "No UDP connection", "Sampling", "Two-way compression", "Download only", "Not negotiated", "P2P · Vanilla",
            "Local CPU   Encode {0}   Decode {1}   µs/msg"),
        ["Simplified Chinese"] = new(
            "原始", "处理后", "节省", "上行", "下行", "合计",
            "未连接 UDP 服务器", "正在采样", "双向压缩", "下行压缩", "未协商压缩", "P2P · 原版传输",
            "本机耗时   压缩 {0}   解压 {1}   微秒/包"),
        ["Traditional Chinese"] = new(
            "原始", "處理後", "節省", "上傳", "下載", "合計",
            "未連線至 UDP 伺服器", "取樣中", "雙向壓縮", "僅下載壓縮", "尚未協商壓縮", "P2P · 原版傳輸",
            "本機耗時   壓縮 {0}   解壓縮 {1}   微秒/封包"),
        ["Japanese"] = new(
            "処理前", "処理後", "削減率", "送信", "受信", "合計",
            "UDP 未接続", "計測中", "双方向圧縮", "受信のみ圧縮", "圧縮未確立", "P2P · 標準通信",
            "処理時間   圧縮 {0}   展開 {1}   µs/件"),
        ["Korean"] = new(
            "원본", "처리 후", "절감률", "송신", "수신", "합계",
            "UDP 연결 없음", "측정 중", "양방향 압축", "수신만 압축", "압축 미협상", "P2P · 기본 전송",
            "처리 시간   압축 {0}   압축 해제 {1}   µs/건"),
        ["German"] = new(
            "Rohdaten", "Verarbeitet", "Ersparnis", "Upload", "Download", "Gesamt",
            "Keine UDP-Verbindung", "Messung läuft", "Beidseitige Kompression", "Nur Download", "Nicht ausgehandelt", "P2P · Standard",
            "Lokal   Komprimieren {0}   Entpacken {1}   µs/Paket"),
        ["French"] = new(
            "Brut", "Traité", "Gain", "Envoi", "Réception", "Total",
            "Aucune connexion UDP", "Mesure en cours", "Compression bidirectionnelle", "Réception seule", "Non négociée", "P2P · Standard",
            "CPU local   Compression {0}   Décompression {1}   µs/msg"),
        ["Russian"] = new(
            "До", "После", "Экономия", "Отправка", "Приём", "Всего",
            "Нет соединения UDP", "Замер", "Двустороннее сжатие", "Только приём", "Сжатие не согласовано", "P2P · Стандарт",
            "Локально   Сжатие {0}   Распаковка {1}   мкс/пакет"),
        ["Polish"] = new(
            "Przed", "Po", "Oszczędność", "Wysyłanie", "Odbiór", "Razem",
            "Brak połączenia UDP", "Pomiar", "Kompresja dwukierunkowa", "Tylko odbiór", "Nie uzgodniono kompresji", "P2P · Standard",
            "Lokalnie   Kompresja {0}   Dekompresja {1}   µs/pakiet"),
        ["Turkish"] = new(
            "Ham", "İşlenmiş", "Tasarruf", "Gönderim", "Alım", "Toplam",
            "UDP bağlantısı yok", "Ölçülüyor", "Çift yönlü sıkıştırma", "Yalnızca alım", "Sıkıştırma etkin değil", "P2P · Varsayılan",
            "Yerel CPU   Sıkıştırma {0}   Açma {1}   µs/ileti"),
        ["Brazilian Portuguese"] = new(
            "Original", "Processado", "Economia", "Envio", "Recepção", "Total",
            "Sem conexão UDP", "Medindo", "Compressão bidirecional", "Só recepção", "Não negociada", "P2P · Padrão",
            "CPU local   Compressão {0}   Descompressão {1}   µs/msg"),
        ["Castilian Spanish"] = new(
            "Original", "Procesado", "Ahorro", "Subida", "Bajada", "Total",
            "Sin conexión UDP", "Midiendo", "Compresión bidireccional", "Solo bajada", "Sin negociar", "P2P · Estándar",
            "CPU local   Compresión {0}   Descompresión {1}   µs/msj"),
        ["Latinamerican Spanish"] = new(
            "Original", "Procesado", "Ahorro", "Envío", "Recepción", "Total",
            "Sin conexión UDP", "Midiendo", "Compresión bidireccional", "Solo recepción", "Sin negociar", "P2P · Estándar",
            "CPU local   Compresión {0}   Descompresión {1}   µs/msj"),
        ["Finnish (Google Translate)"] = new(
            "Alkuperäinen", "Käsitelty", "Säästö", "Lähetys", "Vastaanotto", "Yhteensä",
            "Ei UDP-yhteyttä", "Mitataan", "Kaksisuuntainen pakkaus", "Vain vastaanotto", "Pakkausta ei sovittu", "P2P · Oletus",
            "Paikallinen   Pakkaus {0}   Purku {1}   µs/viesti")
    };

    internal static OverlayText For(string language) =>
        Languages.TryGetValue(language, out var text) ? text : Languages["English"];
}
#endif
