// Texts of the teams and channels screens: the source catalog (Turkish).
import { defineCatalog } from '@yanki/i18n';

export default defineCatalog({
  sectionLabel: 'Takımlar ve kanallar',
  sectionTitle: 'Takımlar',
  loading: 'Yükleniyor…',
  unavailable: 'Takımlar ve kanallar sunucu güncellenince kullanılabilir.',
  createTeam: 'Takım oluştur',
  noTeams:
    'Henüz bir takımda değilsiniz. Bir takım oluşturabilir ya da bir takım sahibinden sizi eklemesini isteyebilirsiniz.',
  teamsOffline: 'Bağlantı yok. Takımlarınız bağlantı gelince burada görünür.',
  teamsFailed: 'Takımlarınız okunamadı.',
  teamsList: 'Takımlarınız',
  expandTeam: '{name} kanallarını göster',
  collapseTeam: '{name} kanallarını gizle',
  channelsOf: '{name} kanalları',
  browseChannels: 'Bütün kanallar',
  chooseTeam: 'Kanallarını ve üyelerini görmek için bir takım seçin.',
  private: 'Özel',
  public: 'Açık',
  archived: 'Arşivlendi',
  mentions: { other: '{count} bahsetme' },
  unread: { other: '{count} okunmamış mesaj' },
  channelSettings: '{name} kanalının ayrıntıları',
  details: 'Ayrıntılar',
  general: 'Genel',
  you: 'siz',

  // Problems: the server's refusals in the screen's words.
  failedNetwork: 'Sunucuya ulaşılamadı. Bağlantı geri gelince yeniden deneyin.',
  failed: 'İşlem yapılamadı. Yeniden deneyin.',
  membersLoadOffline: 'Üyeler okunamadı: bağlantı yok. Bağlantı gelince yeniden okunacak.',
  channelsLoadOffline: 'Kanallar okunamadı: bağlantı yok. Bağlantı gelince yeniden okunacak.',
  rateLimited: 'Kısa sürede çok değişiklik yapıldı. {seconds} saniye sonra yeniden deneyin.',
  limitText: 'Ad, açıklama ya da konu izin verilenden uzun.',
  limitChannel:
    'Kanal oluşturulamadı: adı ya da konusu çok uzun ya da takımın kanal sayısı sınıra ulaştı.',
  limitPeople: 'Bir seferde en çok 250 kişi eklenebilir.',
  forbidden: 'Bu işlem için yetkiniz yok. Rolünüz bu arada değişmiş olabilir.',
  forbiddenCreateTeam: 'Bu kurulumda takımları yalnız yöneticiler oluşturabilir.',
  forbiddenJoinPrivate:
    'Özel bir kanala kendinizi ekleyemezsiniz; kanalın sahibi ya da yöneticisi sizi eklemeli.',
  forbiddenLastOwner: 'Takımın son sahibi üyeliğe indirilemez. Önce başka birini sahip yapın.',
  forbiddenChannelMember:
    'Bu üyeyi değiştirmeye yetkiniz yok. Kanalın sahibi çıkarılamaz ve rolü değiştirilemez; üyelikle ilgili işlemler için kanalın üyesi olmalısınız.',
  notFound: 'Bu takım ya da kanal artık size açık değil.',
  notFoundPeople: 'Seçilen kişilerden biri bulunamadı, etkin değil ya da takımın üyesi değil.',
  badRequest: 'İstek sunucu tarafından okunamadı.',

  // Dialogs.
  cancel: 'Vazgeç',
  save: 'Kaydet',
  saving: 'Kaydediliyor…',
  saved: 'Kaydedildi.',
  create: 'Oluştur',
  add: 'Ekle',
  remove: 'Çıkar',
  retry: 'Yeniden dene',
  loadMore: 'Daha fazlasını yükle',
  tooLong: 'En çok {max} karakter olabilir.',
  createTeamTitle: 'Yeni takım',
  createTeamDescription:
    'Takımı oluşturan onun sahibi olur. Her takımın bir Genel kanalı vardır; takıma eklenen herkes ona katılır.',
  teamCreated: '{name} takımı oluşturuldu.',
  teamName: 'Takımın adı',
  teamDescription: 'Açıklama',
  editTeam: 'Düzenle',
  editTeamTitle: 'Takımı düzenle',
  createChannel: 'Kanal oluştur',
  createChannelTitle: 'Yeni kanal',
  channelCreated: '{name} kanalı oluşturuldu.',
  channelExists:
    'Bu takımda "{name}" adlı bir kanal zaten var. İkincisi açılmaz; var olanı kullanın.',
  goToChannel: 'Kanala git',
  nameCheckFailed:
    'Takımın kanal listesi okunamadığı için ad denetlenemedi; hiçbir şey değişmedi. Yeniden deneyin.',
  channelCreatedNamesake:
    '"{name}" kanalı oluşturuldu, ama bu takımda aynı adlı başka bir kanal var: biri aynı anda açmış olabilir. İki kanal karışmasın diye birini seçin ya da birinin adını değiştirin.',
  openNewChannel: 'Yeni kanalı aç',
  close: 'Kapat',
  teamExists: {
    one: '"{name}" adlı bir takımınız zaten var:',
    other: '"{name}" adlı {count} takımınız zaten var:',
  },
  teamExistsHint:
    'Yine de oluşturabilirsiniz; takımlar karışmasın diye farklı bir ad ya da açıklama verin.',
  teamNoDescription: 'açıklaması yok',
  channelName: 'Kanalın adı',
  channelTopic: 'Konu',
  visibility: 'Görünürlük',
  publicHint: 'Takımın her üyesi kanalı görür ve katılabilir.',
  privateHint: 'Kanalı yalnız üyeleri görür; üyeleri kanalın sahibi ya da yöneticisi ekler.',
  findPeople: 'Eklenecek kişileri arayın',
  peopleAdded: { '=0': 'Seçilenler zaten üyeydi.', other: '{count} kişi eklendi.' },
  tooManyPeople: 'Bir seferde en çok {max} kişi eklenebilir.',

  // A team's page.
  teamNotFound: 'Bu takım bulunamadı ya da artık üyesi değilsiniz.',
  backToTeams: 'Takımlara dön',
  teamViews: 'Takımın görünümleri',
  tabChannels: 'Kanallar',
  tabMembers: 'Üyeler',
  roleOwner: 'Sahip',
  roleAdmin: 'Kanal yöneticisi',
  roleMember: 'Üye',
  leaveTeam: 'Takımdan ayrıl',
  leaveTeamTitle: '{name} takımından ayrılınsın mı?',
  leaveTeamBody:
    '{name} takımından ve bütün kanallarından çıkarsınız. Yeniden katılmak için bir takım sahibinin sizi eklemesi gerekir.',
  leaveTeamLastOwner:
    '{name} takımının son sahibisiniz. Ayrılırsanız sahiplik takıma en önce katılmış üyeye geçer; başka üye yoksa takım sahipsiz kalır ve sahibini bir yönetici atar. Takımın bütün kanallarından da çıkarsınız.',
  leaveTeamMaybeLastOwner:
    '{name} takımının ve bütün kanallarının üyeliğinden çıkarsınız. Takımın son sahibiyseniz sahiplik takıma en önce katılmış üyeye geçer; başka üye yoksa takım sahipsiz kalır ve sahibini bir yönetici atar.',
  leftTeam: '{name} takımından ayrıldınız.',
  channelNotFound:
    'Bu kanal takımın listesinde yok; arşivlenmiş, silinmiş ya da size kapalı olabilir.',
  joined: '{name} kanalına katıldınız.',
  openChannel: 'Kanalı aç',
  join: 'Katıl',
  joinChannelNamed: '{name} kanalına katıl',
  memberCount: { one: '{count} üye', other: '{count} üye' },
  ownedBy: 'Sahibi: {name}',
  youAreMember: 'Üyesiniz',
  ownerSeesPrivate: 'Takım sahibi olarak görüyorsunuz; içeriği yalnız üyelerine açık',

  // Members.
  members: 'Üyeler',
  addMembers: 'Kişi ekle',
  membersOf: '{name} üyeleri',
  memberActions: '{name} için işlemler',
  addTeamMembersTitle: '{name} takımına kişi ekle',
  addTeamMembersBody: 'Eklenen herkes takımın Genel kanalına da katılır.',
  removeFromTeam: 'Takımdan çıkar',
  removeFromTeamTitle: '{name} takımdan çıkarılsın mı?',
  removeFromTeamBody:
    '{name}, {team} takımından ve özel olanlar dahil bütün kanallarından çıkarılır. Kanal sahibiyse sahiplik kanalın en eski üyesine geçer.',
  makeOwner: 'Takım sahibi yap',
  makeOwnerTitle: '{name} takım sahibi yapılsın mı?',
  makeOwnerBody:
    '{name}, {team} takımının sahibi olur: takımı düzenleyebilir, kişi ekleyip çıkarabilir ve takımın bütün kanallarında kanal sahibinin yetkisini taşır.',
  makeMember: 'Üyeliğe indir',
  makeMemberTitle: '{name} üyeliğe indirilsin mi?',
  makeMemberBody: '{name}, {team} takımının sahiplerinden çıkar ve olağan üye olur.',
  changeRole: 'Rolü değiştir',
  removedFrom: '{name} çıkarıldı.',
  roleChanged: '{name} için rol değişti.',

  // A channel's details.
  channelDetailsTitle: '{name} kanalı',
  state: 'Durum',
  activeState: 'Etkin',
  archivedState: 'Arşivlendi',
  owner: 'Sahibi',
  noOwner: 'Sahibi yok',
  yourRole: 'Rolünüz',
  notMember: 'Üye değilsiniz',
  archivedNote:
    'Kanal arşivlendi: üyeleri okumayı sürdürür, ama arşivden çıkarılana kadar kimse yazamaz, düzenleyemez, tepki veremez ya da silemez.',
  ownerPrivateNote:
    'Bu özel kanalın üyesi değilsiniz. Takım sahibi olarak adını, konusunu ve arşiv durumunu değiştirebilirsiniz; mesajları ve üyeleri yalnız kanalın üyelerine açıktır.',
  editChannel: 'Kanalı düzenle',
  archive: 'Arşivle',
  unarchive: 'Arşivden çıkar',
  archiveTitle: '{name} arşivlensin mi?',
  archiveBody:
    '{name} kanalı arşivlenir: üyeleri eski mesajları okumayı sürdürür, ama kanal arşivden çıkarılana kadar kimse yazamaz, düzenleyemez, tepki veremez ya da silemez.',
  unarchiveTitle: '{name} arşivden çıkarılsın mı?',
  unarchiveBody: '{name} kanalına yeniden yazılabilir.',
  archivedDone: 'Kanal arşivlendi.',
  unarchivedDone: 'Kanal arşivden çıkarıldı.',
  leaveChannel: 'Kanaldan ayrıl',
  leaveChannelTitle: '{name} kanalından ayrılınsın mı?',
  leaveChannelBody:
    '{name} kanalından ayrılırsınız. Açık bir kanalsa sonra yeniden katılabilirsiniz.',
  leaveChannelOwnerBody:
    '{name} kanalının sahibisiniz. Ayrılırsanız sahiplik kanalın en eski üyesine geçer; başka üye yoksa kanal sahipsiz kalır.',
  leftChannel: '{name} kanalından ayrıldınız.',
  addChannelMembersTitle: '{name} kanalına kişi ekle',
  addChannelMembersBody:
    'Yalnız takımın üyeleri eklenebilir. Eklenen kişi kanalın bütün geçmişini görür.',
  removeFromChannel: 'Kanaldan çıkar',
  removeFromChannelTitle: '{name} kanaldan çıkarılsın mı?',
  removeFromChannelBody:
    '{name}, {channel} kanalından çıkarılır ve kanalın mesajlarını artık göremez.',
  makeAdmin: 'Kanal yöneticisi yap',
  makeAdminTitle: '{name} kanal yöneticisi yapılsın mı?',
  makeAdminBody:
    '{name}, {channel} kanalının yöneticisi olur: kanalı düzenleyebilir, kişi ekleyip çıkarabilir ve başkalarının mesajlarını kaldırabilir.',
  removeAdmin: 'Yöneticilikten al',
  removeAdminTitle: '{name} yöneticilikten alınsın mı?',
  removeAdminBody: '{name}, {channel} kanalında olağan üye olur.',
});
