// Development gallery: every kit component in the light and the dark theme side by side, plus the
// page-wide theme and language switches. Sample texts are fixtures, not product texts.
import { Bell, MessageSquare, MoreHorizontal, Settings, Trash2, Users } from 'lucide-react';
import { StrictMode, useState } from 'react';
import { createRoot } from 'react-dom/client';
import '../../styles/index.css';
import {
  announce,
  Avatar,
  Badge,
  Banner,
  Button,
  Dialog,
  DialogClose,
  IconButton,
  initUi,
  Logo,
  Menu,
  MenuCheckboxItem,
  MenuItem,
  MenuRadioGroup,
  MenuRadioItem,
  MenuSeparator,
  setLocalePreference,
  setThemePreference,
  Spinner,
  TextField,
  UiProvider,
  useFormatters,
  useListNavigation,
  useLocalePreference,
  useThemePreference,
} from '../index.ts';
import { CallShowcase } from '../call/Showcase.tsx';
import { RadioGroup } from '../RadioGroup.tsx';
import { Switch } from '../Switch.tsx';

const people = ['Ayşe Yılmaz', 'İlker Şahin', 'Can Öztürk', 'Irmak Çelik', 'Ömer Güneş'];

function ListDemo() {
  const [active, setActive] = useState(0);
  const [selected, setSelected] = useState(0);
  const nav = useListNavigation({
    count: people.length,
    activeIndex: active,
    onActiveIndexChange: setActive,
  });
  return (
    <ul
      role="listbox"
      aria-label="Kişiler"
      {...nav.getListProps()}
      onKeyDown={nav.onKeyDown}
      className="flex flex-col rounded-md border border-line bg-surface p-1"
    >
      {people.map((name, index) => (
        <li
          key={name}
          {...nav.getItemProps(index)}
          aria-selected={index === selected}
          role="option"
          onClick={() => {
            setSelected(index);
          }}
          onKeyDown={(event) => {
            if (event.key === 'Enter' || event.key === ' ') setSelected(index);
          }}
          className="focus-inset flex cursor-pointer items-center gap-2 rounded-sm px-2 py-1.5 hover:bg-hover aria-selected:selected-row"
        >
          <Avatar name={name} size="sm" presence={index % 2 === 0 ? 'online' : 'offline'} />
          <span className="flex-1">{name}</span>
          {index === 1 ? <Badge count={120} label="120 okunmamış mesaj" /> : null}
        </li>
      ))}
    </ul>
  );
}

function Showcase() {
  const [dialog, setDialog] = useState(false);
  const [confirm, setConfirm] = useState(false);
  const [muted, setMuted] = useState(false);
  const [level, setLevel] = useState('all');
  const [notify, setNotify] = useState(true);
  const [choice, setChoice] = useState<'a' | 'b'>('a');
  const format = useFormatters();
  const [now] = useState(() => Date.now());
  return (
    <div className="flex flex-col gap-6 bg-canvas p-6 text-fg">
      <section className="flex items-center gap-3">
        <Logo />
        <span className="text-xl font-semibold">Yankı</span>
      </section>
      <section className="flex flex-wrap items-center gap-2">
        <Button variant="primary">Gönder</Button>
        <Button>İptal</Button>
        <Button variant="ghost">Daha fazla</Button>
        <Button variant="danger">Sil</Button>
        <Button variant="primary" disabled>
          Devre dışı
        </Button>
        <Button size="sm">Küçük</Button>
        <IconButton label="Sohbet" icon={<MessageSquare aria-hidden />} />
        <IconButton label="Takımlar" icon={<Users aria-hidden />} />
        <Spinner />
      </section>
      <section className="grid gap-3 sm:grid-cols-2">
        <TextField label="Kullanıcı adı" placeholder="ad.soyad" hint="Kurum hesabınız" />
        <TextField label="Parola" type="password" error="Parola yanlış" />
        <TextField label="Kişi ara" hideLabel placeholder="Kişi ara" />
      </section>
      <section className="flex flex-col gap-2">
        <Banner tone="info" title="Bilgi">
          Yankı başka bir sekmede açık.
        </Banner>
        <Banner tone="warning" action={<Button size="sm">Yeniden dene</Button>}>
          Bağlantı yeniden kuruluyor.
        </Banner>
        <Banner tone="danger" onDismiss={() => undefined}>
          Mesaj gönderilemedi.
        </Banner>
      </section>
      <section className="grid gap-4 sm:grid-cols-2">
        <ListDemo />
        <div className="flex flex-col gap-4">
          <RadioGroup
            legend="Seçenek"
            value={choice}
            onValueChange={setChoice}
            options={[
              { value: 'a', label: 'Birinci', description: 'Açıklama metni' },
              { value: 'b', label: 'İkinci' },
            ]}
          />
          <Switch
            label="Bildirimler"
            description="Masaüstü bildirimi göster"
            checked={notify}
            onCheckedChange={setNotify}
          />
        </div>
      </section>
      <section className="flex flex-wrap items-center gap-2">
        <Menu trigger={<IconButton label="Diğer işlemler" icon={<MoreHorizontal aria-hidden />} />}>
          <MenuItem
            icon={<Bell aria-hidden />}
            onSelect={() => {
              announce('Seçildi');
            }}
          >
            Bildirim ayarları
          </MenuItem>
          <MenuCheckboxItem checked={muted} onCheckedChange={setMuted}>
            Sessize al
          </MenuCheckboxItem>
          <MenuSeparator />
          <MenuRadioGroup value={level} onValueChange={setLevel}>
            <MenuRadioItem value="all">Tüm mesajlar</MenuRadioItem>
            <MenuRadioItem value="mentions">Yalnız bahsedilince</MenuRadioItem>
          </MenuRadioGroup>
          <MenuSeparator />
          <MenuItem
            icon={<Trash2 aria-hidden />}
            danger
            onSelect={() => {
              setConfirm(true);
            }}
          >
            Sil
          </MenuItem>
        </Menu>
        <Dialog
          open={confirm}
          onOpenChange={setConfirm}
          title="Sohbet silinsin mi?"
          footer={
            <>
              <DialogClose>
                <Button>İptal</Button>
              </DialogClose>
              <DialogClose>
                <Button variant="danger">Sil</Button>
              </DialogClose>
            </>
          }
        >
          {null}
        </Dialog>
        <Button
          onClick={() => {
            setDialog(true);
          }}
        >
          Pencere aç
        </Button>
        <Dialog
          open={dialog}
          onOpenChange={setDialog}
          title="Yeni sohbet"
          description="Kişi seçin."
          footer={
            <>
              <DialogClose>
                <Button>İptal</Button>
              </DialogClose>
              <Button variant="primary">Başlat</Button>
            </>
          }
        >
          <TextField label="Kişi ara" />
        </Dialog>
      </section>
      <section className="text-sm text-fg-muted">
        {format.dateTime(now)} · {format.relativeTime(now - 180_000, now)} ·{' '}
        {format.list(['Ali', 'Ayşe', 'Can'])} · {format.number(1234567.5)}
      </section>
      <CallShowcase />
    </div>
  );
}

function Gallery() {
  const theme = useThemePreference();
  const locale = useLocalePreference();
  return (
    <UiProvider>
      <header className="flex flex-wrap items-center gap-4 border-b border-line bg-surface p-3">
        <Settings aria-hidden className="size-(--yk-size-icon-md)" />
        <RadioGroup
          legend="Sayfa teması"
          value={theme}
          onValueChange={setThemePreference}
          options={[
            { value: 'system', label: 'Sistem' },
            { value: 'light', label: 'Açık' },
            { value: 'dark', label: 'Koyu' },
          ]}
          className="flex-row"
        />
        <RadioGroup
          legend="Dil"
          value={locale}
          onValueChange={setLocalePreference}
          options={[
            { value: 'system', label: 'Tarayıcı' },
            { value: 'tr', label: 'Türkçe' },
            { value: 'en', label: 'English' },
          ]}
        />
      </header>
      <main className="grid lg:grid-cols-2">
        <div data-theme="light">
          <Showcase />
        </div>
        <div data-theme="dark">
          <Showcase />
        </div>
      </main>
    </UiProvider>
  );
}

initUi();
const container = document.getElementById('root');
if (container === null) throw new Error('gallery has no #root');
createRoot(container).render(
  <StrictMode>
    <Gallery />
  </StrictMode>,
);
