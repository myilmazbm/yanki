// Texts of the sign-in screens. Turkish is the source and defines the type; i18n.en.ts follows.
export const tr = {
  title: 'Yankı’ya giriş yapın',
  tryingWindows: 'Windows hesabınızla giriş yapılıyor…',
  windowsButton: 'Windows hesabıyla giriş yap',
  oidcHeading: 'Kurum hesabıyla giriş',
  oidcButton: (name: string) => `${name} ile giriş yap`,
  ldapHeading: 'Kullanıcı adı ve parola',
  userName: 'Kullanıcı adı',
  userNameHint: 'kullanici@corp.example biçiminde',
  password: 'Parola',
  submit: 'Giriş yap',
  submitting: 'Giriş yapılıyor…',
  userNameShape: 'Kullanıcı adını kullanici@corp.example biçiminde yazın.',
  passwordRequired: 'Parolayı yazın.',
  signInFailed: 'Kullanıcı adı ya da parola yanlış.',
  tooManyAttempts: (seconds: number | undefined) =>
    seconds === undefined
      ? 'Çok fazla deneme yapıldı. Biraz sonra yeniden deneyin.'
      : `Çok fazla deneme yapıldı. ${String(seconds)} saniye sonra yeniden deneyin.`,
  httpsRequired: 'Parolayla giriş yalnız güvenli (https) bağlantıda yapılabilir.',
  unavailable: 'Giriş şu anda yapılamıyor. Biraz sonra yeniden deneyin.',
  notAvailable: 'Bu giriş yöntemi bu sunucuda açık değil.',
  network: 'Sunucuya ulaşılamadı. Bağlantınızı denetleyip yeniden deneyin.',
  unexpected: 'Beklenmeyen bir yanıt alındı. Yeniden deneyin.',
  windowsRefused: 'Windows hesabıyla giriş yapılamadı. Başka bir yöntem deneyin.',
  signOutUnconfirmed:
    'Oturumu kapatma isteği sunucuya ulaşmadı; oturumunuz sunucuda hâlâ açık olabilir.',
  retrySignOut: 'Oturumu kapatmayı yeniden dene',
  signOutDone: 'Oturum kapatıldı.',
};

export type AuthMessages = typeof tr;
