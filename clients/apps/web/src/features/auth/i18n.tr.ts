// Texts of the sign-in screens: the source catalog (Turkish).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  title: 'Giriş yapın',
  tryingWindows: 'Windows hesabınızla giriş yapılıyor…',
  windowsButton: 'Windows hesabıyla giriş yap',
  oidcHeading: 'Kurum hesabıyla giriş',
  oidcButton: '{name} ile giriş yap',
  or: 'ya da',
  ldapHeading: 'Kullanıcı adı ve parola',
  userName: 'Kullanıcı adı',
  userNameHint: 'kullanici@corp.example biçiminde',
  password: 'Parola',
  submit: 'Giriş yap',
  submitting: 'Giriş yapılıyor…',
  userNameShape: 'Kullanıcı adını kullanici@corp.example biçiminde yazın.',
  passwordRequired: 'Parolayı yazın.',
  signInFailed: 'Kullanıcı adı ya da parola yanlış.',
  tooManyAttempts: 'Çok fazla deneme yapıldı. Biraz sonra yeniden deneyin.',
  tooManyAttemptsFor: { other: 'Çok fazla deneme yapıldı. {count} saniye sonra yeniden deneyin.' },
  httpsRequired: 'Parolayla giriş yalnız güvenli (https) bağlantıda yapılabilir.',
  unavailable: 'Giriş şu anda yapılamıyor. Biraz sonra yeniden deneyin.',
  notAvailable: 'Bu giriş yöntemi bu sunucuda açık değil.',
  network: 'Sunucuya ulaşılamadı. Bağlantınızı denetleyip yeniden deneyin.',
  unexpected: 'Beklenmeyen bir yanıt alındı. Yeniden deneyin.',
  windowsRefused: 'Windows hesabıyla giriş yapılamadı. Başka bir yöntem deneyin.',
  oidcFailed: 'Kurum hesabıyla giriş yapılamadı. Sorun sürerse yöneticinize başvurun.',
  oidcUnavailable:
    'Kurum hesabıyla giriş şu anda yapılamıyor. Biraz sonra yeniden deneyin ya da başka bir yöntem seçin.',
  oidcExpired: 'Giriş denemesinin geçerliliği kalmadı. Girişi yeniden başlatın.',
  oidcProvider: 'Giriş, kimlik sağlayıcısında tamamlanmadı. Yeniden deneyin.',
  oidcAccount: 'Hesabınızla {product} kullanılamıyor. Yöneticinize başvurun.',
  sessionRevoked: 'Oturumunuz kapatıldı. Devam etmek için yeniden giriş yapın.',
  sessionExpired: 'Oturumunuzun süresi doldu. Devam etmek için yeniden giriş yapın.',
  signOutUnconfirmed:
    'Oturumu kapatma isteği sunucuya ulaşmadı; oturumunuz sunucuda hâlâ açık olabilir.',
  retrySignOut: 'Oturumu kapatmayı yeniden dene',
  signOutIncomplete:
    'Oturum kapatılırken bu tarayıcıdaki bazı işlemler tamamlanamadı; yerel veriler silinmemiş olabilir. Ortak bir bilgisayardaysanız yöneticinize haber verin.',
  previousDataLeft:
    'Önceki oturumun verileri silinemediği için hâlâ bu cihazda; öteki {product} sekmelerini kapatıp yeniden giriş yapın, veriler girişte silinir.',
  signOutDone: 'Oturum kapatıldı.',
});
