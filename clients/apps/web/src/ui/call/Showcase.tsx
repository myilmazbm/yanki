// The call kit's part of the development gallery (`/src/ui/gallery/`): every piece in its states.
// Sample names and texts are fixtures, not product texts. No media: the tiles' "video" is an
// empty element, and nothing here asks for a device.
import { Settings2, Pin, UserMinus } from 'lucide-react';
import { useState } from 'react';
import { Button, IconButton, Menu, MenuItem, MenuSeparator } from '../index.ts';
import './call.css';
import { CallAction, CallToggle } from './CallControls.tsx';
import { CallStrip } from './CallStrip.tsx';
import { DeviceMenuGroup, DeviceSelect, LevelMeter } from './DeviceSelect.tsx';
import { IncomingCallBox, IncomingCallStack } from './IncomingCall.tsx';
import { TileGrid } from './TileGrid.tsx';
import { VideoTile } from './VideoTile.tsx';

const microphones = [
  { id: 'default', label: 'Varsayılan - Mikrofon Dizisi' },
  { id: 'headset', label: 'Kulaklık Mikrofonu' },
  { id: 'hidden', label: '' },
];
const cameras = [{ id: 'cam', label: 'Tümleşik Kamera' }];
const names = [
  'Ayşe Yılmaz',
  'İlker Şahin',
  'Can Öztürk',
  'Irmak Çelik',
  'Ömer Güneş',
  'Deniz Aydın',
  'Selin Kaya',
  'Emre Doğan',
  'Zeynep Arslan',
  'Burak Koç',
  'Elif Kurt',
  'Mert Polat',
  'Ece Yıldız',
  'Kaan Aksoy',
  'Derya Bulut',
  'Onur Çetin',
  'Gizem Erdem',
  'Tolga Uçar',
  'Pınar Taş',
  'Serkan Işık',
  'Nazlı Ekinci',
  'Barış Tekin',
  'Ceren Özkan',
];

function TileMenu() {
  return (
    <Menu
      align="end"
      trigger={
        <IconButton label="Katılımcı işlemleri" icon={<Settings2 aria-hidden />} size="sm" />
      }
    >
      <MenuItem icon={<Pin aria-hidden />} onSelect={() => undefined}>
        Sabitle
      </MenuItem>
      <MenuItem icon={<UserMinus aria-hidden />} danger onSelect={() => undefined}>
        Toplantıdan çıkar
      </MenuItem>
    </Menu>
  );
}

function GridDemo() {
  const [layout, setLayout] = useState<'grid' | 'speaker'>('grid');
  const [count, setCount] = useState(23);
  const [visible, setVisible] = useState<readonly string[]>([]);
  const keys = names.slice(0, count);
  return (
    <div className="yc:flex yc:flex-col yc:gap-2">
      <div className="yc:flex yc:flex-wrap yc:items-center yc:gap-2">
        <Button
          size="sm"
          onClick={() => {
            setLayout(layout === 'grid' ? 'speaker' : 'grid');
          }}
        >
          {layout === 'grid' ? 'Konuşmacı görünümü' : 'Izgara görünümü'}
        </Button>
        <Button
          size="sm"
          onClick={() => {
            setCount(count === 23 ? 5 : 23);
          }}
        >
          {count === 23 ? '5 kişi' : '23 kişi'}
        </Button>
        <span className="yc:text-xs yc:text-fg-muted">Görünen: {visible.join(', ')}</span>
      </div>
      <TileGrid
        keys={keys}
        maxTiles={16}
        layout={layout}
        speaker="Can Öztürk"
        onVisibleChange={setVisible}
        renderTile={(key) => (
          <VideoTile
            name={key}
            videoOn={false}
            muted={key === 'İlker Şahin'}
            speaking={key === 'Can Öztürk'}
            {...(key === 'Irmak Çelik' ? { quality: 'poor' as const } : {})}
          />
        )}
        className="yc:h-96 yc:resize-y yc:overflow-hidden yc:rounded-md yc:border yc:border-line yc:p-2"
      />
    </div>
  );
}

export function CallShowcase() {
  const [mic, setMic] = useState('default');
  const [micOn, setMicOn] = useState(true);
  const [cameraOn, setCameraOn] = useState(false);
  const [ringing, setRinging] = useState<readonly string[]>([]);
  return (
    <div className="yc:flex yc:flex-col yc:gap-6">
      <CallStrip
        kind="call"
        participants={names.slice(0, 5)}
        count={5}
        duration="12:04"
        joined={false}
        onAction={() => undefined}
      />
      <CallStrip
        kind="meeting"
        participants={names.slice(0, 2)}
        count={2}
        joined
        onAction={() => undefined}
      />
      <section className="yc:grid yc:gap-4 yc:sm:grid-cols-3">
        <DeviceSelect
          kind="microphone"
          devices={microphones}
          value={mic}
          onValueChange={setMic}
          preview={<LevelMeter level={0.6} />}
        />
        <DeviceSelect
          kind="speaker"
          devices={[]}
          value={undefined}
          onValueChange={() => undefined}
        />
        <DeviceSelect
          kind="camera"
          devices={cameras}
          value={undefined}
          onValueChange={() => undefined}
          blocked
          hint={
            <>
              Tarayıcının adres çubuğundaki kamera simgesinden izin verin.{' '}
              <Button size="sm">Yeniden dene</Button>
            </>
          }
        />
      </section>
      <section className="yc:flex yc:flex-wrap yc:items-center yc:gap-2">
        <CallToggle
          kind="microphone"
          on={micOn}
          onToggle={() => {
            setMicOn(!micOn);
          }}
          shortcut="Ctrl+Shift+M"
          ariaKeyShortcuts="Control+Shift+M"
        />
        <CallToggle
          kind="camera"
          on={cameraOn}
          onToggle={() => {
            setCameraOn(!cameraOn);
          }}
        />
        <CallToggle kind="camera" on={false} busy onToggle={() => undefined} />
        <CallToggle
          kind="screen"
          on={false}
          onToggle={() => undefined}
          disabledReason="İzleyiciler ekran paylaşamaz."
        />
        <Menu trigger={<CallAction kind="more" />}>
          <DeviceMenuGroup
            kind="microphone"
            devices={microphones}
            value={mic}
            onValueChange={setMic}
          />
          <MenuSeparator />
          <DeviceMenuGroup
            kind="speaker"
            devices={[]}
            value={undefined}
            onValueChange={() => undefined}
          />
        </Menu>
        <CallAction kind="leave" />
        <CallAction kind="end" />
      </section>
      <section className="yc:grid yc:gap-3 yc:sm:grid-cols-3">
        <VideoTile name="Ayşe Yılmaz" videoOn={false} speaking menu={<TileMenu />} />
        <VideoTile name="İlker Şahin" videoOn={false} muted pinned quality="poor" />
        <VideoTile name="Can Öztürk" self videoOn>
          <video muted playsInline />
        </VideoTile>
        <VideoTile name="Irmak Çelik" variant="screen" videoOn quality="lost">
          <video muted playsInline />
        </VideoTile>
      </section>
      <GridDemo />
      <section className="yc:flex yc:max-w-(--yk-layout-dialog-sm) yc:flex-col yc:gap-2">
        <IncomingCallBox
          callerName="Ayşe Yılmaz"
          media="video"
          remainingSeconds={27}
          onAnswer={() => undefined}
          onAnswerWithoutVideo={() => undefined}
          onDecline={() => undefined}
        />
        <IncomingCallBox
          callerName="İlker Şahin"
          conversationName="Operasyon"
          media="audio"
          remainingSeconds={12}
          busy
          onAnswer={() => undefined}
          onDecline={() => undefined}
        />
        <IncomingCallBox
          callerName="Can Öztürk"
          media="audio"
          quiet
          remainingSeconds={30}
          onAnswer={() => undefined}
          onDecline={() => undefined}
        />
        <Button
          onClick={() => {
            setRinging([...ringing, names[ringing.length % names.length] ?? '']);
          }}
        >
          Gelen arama gönder (Ctrl+Shift+Boşluk ile odaklan)
        </Button>
      </section>
      {ringing.length === 0 ? null : (
        <IncomingCallStack>
          {ringing.map((name, index) => {
            const remove = () => {
              setRinging(ringing.filter((_, other) => other !== index));
            };
            return (
              <IncomingCallBox
                key={`${String(index)}:${name}`}
                callerName={name}
                media={index % 2 === 0 ? 'video' : 'audio'}
                remainingSeconds={30}
                onAnswer={remove}
                onAnswerWithoutVideo={remove}
                onDecline={remove}
              />
            );
          })}
        </IncomingCallStack>
      )}
    </div>
  );
}
