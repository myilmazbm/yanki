// Texts of the shell (frame, navigation, connection, errors). Turkish is the source and defines
// the type; i18n.en.ts follows.
export const tr = {
  appName: 'Yankı',
  skipToContent: 'İçeriğe geç',
  navLabel: 'Ana gezinme',
  navChat: 'Sohbet',
  navTeams: 'Takımlar',
  navActivity: 'Etkinlik',
  navSearch: 'Arama',
  navSettings: 'Ayarlar',
  navAdmin: 'Yönetim',
  comingSoon: 'Yakında',
  listLabel: 'Liste',
  chatListPlaceholder: 'Sohbetleriniz burada listelenecek.',
  chatMainPlaceholder: 'Bir sohbet seçin.',
  connecting: 'Bağlanıyor…',
  offline: 'Çevrimdışısınız. Bağlantı geri gelince yeniden bağlanılacak.',
  account: (name: string) => `${name} hesabı`,
  signOut: 'Oturumu kapat',
  signingOut: 'Oturum kapatılıyor…',
  signOutFailed: 'Oturum kapatılamadı. Yeniden deneyin.',
  chunkFailed: 'Uygulamanın bir parçası yüklenemedi; yeni bir sürüm yayımlanmış olabilir.',
  reload: 'Sayfayı yeniden yükle',
  routeError: 'Bir şeyler ters gitti.',
  serverUnreachable: 'Sunucuya ulaşılamıyor.',
  retry: 'Yeniden dene',
  notFound: 'Bu sayfa bulunamadı.',
  goHome: 'Ana sayfaya dön',
  adminTitle: 'Yönetim paneli',
  adminPlaceholder: 'Yönetim ekranları burada olacak.',
};

export type ShellMessages = typeof tr;
