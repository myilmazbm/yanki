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
  keyboardSecond: 47,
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

/** The fix round after step B: the admin screens' walk and the membership changes. */
export const PEOPLE_R = {
  /** Reports a client error, then the administrator ends their session. */
  adminScreens: 52,
  /** The team's first owner, then three members in the order they join. */
  membership: [48, 49, 50, 51],
} as const;

/** The loss audit's flow (B12): the first writes before the second opens the app. */
export const PEOPLE_L = {
  lossAudit: [53, 54],
} as const;

/** The revisit of a conversation opened a moment ago (B13; one person, a team of their own). */
export const PEOPLE_S = {
  revisit: 55,
} as const;

/** Actions while the network is cut (B14): a pair, and one person in a fresh page. */
export const PEOPLE_O = {
  offlineActions: [56, 57],
  freshPage: 58,
} as const;

/**
 * Names, search results and group details (B15–B17): one person with two teams, a pair for a
 * search hit in a reply, and a group's three people (its owner, a member, the one added).
 */
export const PEOPLE_N = {
  names: 59,
  replyHit: [60, 61],
  group: [62, 63, 64],
} as const;

/** A link to one of the app's own messages (B18; one person, a team of their own). */
export const PEOPLE_K = {
  links: 65,
} as const;

/** A mention in a thread reply the reader never drew (B19, P20 (hc)): its writer and its reader. */
export const PEOPLE_U = {
  seen: [66, 67],
} as const;

/** The file policy on the admin panel (B20): the user whose uploads the new limit judges. */
export const PEOPLE_F = {
  adminFiles: 68,
} as const;

/**
 * The file flows (m4-web-files). The first two use the product node (scanning off: "not scanned"
 * under both values of the policy, and a reload during an upload); the others the test node, which
 * has a database of its own with the same seeded users.
 */
export const PEOPLE_FILES = {
  unscanned: [69, 70],
  verdicts: [71, 72],
  keyboard: [73, 74],
} as const;

/** File search (m4-search-files): the sender of a file without a caption and the one who finds it. */
export const PEOPLE_SEARCH_FILES = {
  byName: [78, 79],
} as const;

/** The storage upgrade with an open M3 tab (A16): the person with the M3 tab, and the one they write to. */
export const PEOPLE_UPGRADE_M3 = {
  m3Tab: [80, 81],
} as const;

/**
 * A tab of an older version (A17, A18): the person whose second tab finds the store newer, and the one
 * they write to from the working tab; then a person whose active tab hands over to a newer one.
 */
export const PEOPLE_OUTDATED_TAB = {
  useHere: [82, 83],
  handOver: 84,
} as const;

/** A meeting's link where meetings do not exist (B21, P43 d): the person who opens it. */
export const PEOPLE_MEETING = {
  unavailable: 85,
} as const;

/**
 * Level 5 (m5-level5): on the node without a media node, the person whose page asks for nothing of
 * calls (B22); on the test node, which has a media node's name and address, the person whose page
 * loads the calls' idle chunk (B23).
 */
export const PEOPLE_CALLS = {
  notAnnounced: 86,
  announced: 87,
} as const;

/** The first real call (C1, m5-e2e-rig): the caller and the one who answers, on the node with media. */
export const PEOPLE_MEDIA = {
  firstCall: [88, 89],
} as const;

/**
 * The real meeting flows (E1-E5, m5-e2e-meetings), on the node with media; 111 to 130 are this
 * package's (91 to 110 are the call flows'). E1: the creator, the one who opens the link signed in,
 * the one who opens it signed out. E2: the sharer, the second who tries to share, a watcher. E3: the
 * host, the one muted and made co-host, the one removed. E4: the host, the viewer promoted and
 * demoted, the viewer whose token tries to publish. E5: the person whose view shows few, and the
 * others.
 */
export const PEOPLE_E = {
  link: [111, 112, 113],
  share: [114, 115, 116],
  host: [117, 118, 119],
  webinar: [120, 121, 122],
  many: [123, 124, 125, 126, 127, 128, 129, 130],
  /** E6 (m5-audit-tests): the host, and the one removed who tries again after LiveKit restarted. */
  removedRestart: [141, 142],
  /** E7 (m5-fix-calls-client): the host, and the one whose connection is cut until the seat is gone. */
  dropped: [144, 145],
  /** E8 (m5-fix-calls-client): the group's owner, a member, the one added while its meeting runs. */
  added: [146, 147, 148],
} as const;

/** The start screen's own retries (A19): the person whose page opens while the node does not answer. */
export const PEOPLE_START = {
  serverAway: 143,
} as const;

// The real call flows (D1-D9, m5-e2e-calls) have 91-110, D10 (m5-calls-media-gone) 131-134, D11
// (m5-e2e-api-restart) 135-138 and D12 (m5-audit-tests) 139-140 (`PEOPLE_CALLS_REAL` in
// flows/calls-real.ts); E6 (m5-audit-tests) has 141-142 (`PEOPLE_E`). 143 is `PEOPLE_START`'s; E7 and E8
// (m5-fix-calls-client) have 144-148, the last of the rig's seeded users (`RIG_USERS` in rig/rig-info.ts is 149): a new flow raises `RIG_USERS` for its people
// instead of reusing an ordinal of another flow.
