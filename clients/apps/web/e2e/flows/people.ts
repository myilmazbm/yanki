// Which seeded user plays in which flow: every flow has its own people, so no flow sees another
// flow's conversations or ends another flow's session, and a single flow can run alone. User 0 is
// the organisation administrator (rig/server.ts).
export const ADMIN = 0;

export const PEOPLE = {
  session: 1,
  dm: [2, 3],
  reconnect: [4, 5],
  tabs: [6, 7],
  upgrade: [8, 9],
  lazyPart: 10,
  signOut: [11, 12],
  revokedLive: 13,
  revokedAtLoad: 14,
  keyboard: [15, 16],
  jump: [23, 24],
  englishDark: [17, 18],
  notifications: [19, 20],
  firstNotification: [25, 26],
  drafts: [21, 22],
} as const;

/** Step B: teams, channels, search and the admin panel (three people where a stranger matters). */
export const PEOPLE_B = {
  openChannel: [27, 28],
  privateChannel: [29, 30, 31],
  search: [32, 33, 34],
  admin: [35, 36],
} as const;

/** Step B, message screens. */
export const PEOPLE_M = {
  thread: [37, 38],
  reaction: [39, 40],
  edit: [41, 42],
  mention: [43, 44],
  firstMessages: [45, 46],
} as const;
