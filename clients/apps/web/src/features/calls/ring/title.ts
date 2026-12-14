// The tab's title while a call rings (docs/m5-plan.md T13): "Ayşe arıyor · (3) Yankı", put in
// front of the title the application keeps (its unread count, `features/settings`). The title's
// owner may write it at any moment (a new unread conversation): the mark is put back in front.

/** Between the mark and the title (punctuation, the same in every language). */
const SEPARATOR = ' · ';

export interface TitleMark {
  /** Puts `text` in front of the title; `null` takes it away. */
  set(text: string | null): void;
}

/** The mark on `doc`'s title, kept in front while the title's owner writes it. */
export function createTitleMark(doc: Document = document): TitleMark {
  let mark: string | null = null;
  /** The title as its owner wrote it. */
  let base = doc.title;
  let observer: MutationObserver | null = null;

  const prefix = (): string => (mark === null ? '' : `${mark}${SEPARATOR}`);
  const apply = (): void => {
    const wanted = `${prefix()}${base}`;
    if (doc.title !== wanted) doc.title = wanted;
  };
  const onChange = (): void => {
    if (mark === null) return;
    const title = doc.title;
    if (title === `${prefix()}${base}`) return;
    // The owner wrote it: that is the new base (without a mark it may still carry).
    base = title.startsWith(prefix()) ? title.slice(prefix().length) : title;
    apply();
  };

  return {
    set(text) {
      if (text === mark) return;
      // The title as it is now, without the old mark (its owner may have written it since the
      // last change was observed).
      const old = prefix();
      const title = doc.title;
      base = old !== '' && title.startsWith(old) ? title.slice(old.length) : title;
      mark = text;
      if (mark === null) {
        observer?.disconnect();
        observer = null;
        if (doc.title !== base) doc.title = base;
        return;
      }
      apply();
      if (observer === null && typeof MutationObserver !== 'undefined') {
        observer = new MutationObserver(onChange);
        observer.observe(doc.head, { subtree: true, childList: true, characterData: true });
      }
    },
  };
}
