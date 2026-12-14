//! The few texts the shell itself shows (tray, download prompt, notices and the tray's question during a call). Turkish is the source, English follows;
//! the language is Windows' display language. The local pages carry their own two catalogs (local/i18n.js).

pub struct Strings {
    pub app_name: &'static str,
    pub tray_unread: &'static str,
    pub menu_open: &'static str,
    pub menu_change_address: &'static str,
    pub menu_autostart: &'static str,
    pub menu_update_retry: &'static str,
    pub menu_quit: &'static str,
    pub download_prompt_title: &'static str,
    pub download_prompt_body: &'static str,
    pub download_done_title: &'static str,
    pub download_done_body: &'static str,
    pub download_failed_title: &'static str,
    pub download_held_body: &'static str,
    /// The tray's Quit while this device is in a call (K7).
    pub quit_in_call_title: &'static str,
    pub quit_in_call_body: &'static str,
}

pub static TR: Strings = Strings {
    app_name: "Yankı",
    tray_unread: "Yankı: {n} okunmamış konuşma",
    menu_open: "Yankı'yı aç",
    menu_change_address: "Sunucu adresini değiştir",
    menu_autostart: "Oturum açılınca başlat",
    menu_update_retry: "Güncellemeyi yeniden dene",
    menu_quit: "Çık",
    download_prompt_title: "Yankı: çalıştırılabilir dosya",
    download_prompt_body: "\"{name}\" bilgisayarınızda program çalıştırabilecek türde bir dosya.\n\nGöndereni tanıyor ve dosyayı bekliyorsanız kaydedin. Kaydedilsin mi?",
    download_done_title: "İndirme tamamlandı",
    download_done_body: "{name} İndirilenler klasörüne kaydedildi.",
    download_failed_title: "İndirme tamamlanamadı",
    download_held_body: "{name} kaydedilemedi: Windows'un dosya denetimi indirmeyi tamamlamadı.",
    quit_in_call_title: "Yankı",
    quit_in_call_body: "Aramadasınız; ayrılıp çıkılsın mı?",
};

pub static EN: Strings = Strings {
    app_name: "Yankı",
    tray_unread: "Yankı: {n} unread conversations",
    menu_open: "Open Yankı",
    menu_change_address: "Change server address",
    menu_autostart: "Start when I sign in",
    menu_update_retry: "Try the update again",
    menu_quit: "Quit",
    download_prompt_title: "Yankı: executable file",
    download_prompt_body: "\"{name}\" is a type of file that can run programs on your computer.\n\nSave it only if you know the sender and expected the file. Save it?",
    download_done_title: "Download complete",
    download_done_body: "{name} was saved to your Downloads folder.",
    download_failed_title: "Download failed",
    download_held_body: "{name} was not saved: the Windows file check did not let the download finish.",
    quit_in_call_title: "Yankı",
    quit_in_call_body: "You are in a call. Leave it and quit?",
};

/// `tr` when Windows' display language is Turkish, `en` otherwise.
pub fn language() -> &'static str {
    #[cfg(windows)]
    {
        // LANG_TURKISH is 0x1F; the primary language is the low 10 bits of the LANGID.
        let id = unsafe { windows::Win32::Globalization::GetUserDefaultUILanguage() };
        if id & 0x3ff == 0x1f {
            return "tr";
        }
    }
    "en"
}

pub fn strings(language: &str) -> &'static Strings {
    if language == "tr" {
        &TR
    } else {
        &EN
    }
}

pub fn fill(template: &str, key: &str, value: &str) -> String {
    template.replace(&format!("{{{key}}}"), value)
}
