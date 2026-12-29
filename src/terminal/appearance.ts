/**
 * Whether an appearance may change the size of the terminal's cells, and so its grid: only the font and its size do. The
 * background's opacity comes by itself as a pane goes onto the zoom's card or off it, while the pane is changing size: a fit
 * made for it would resize the pseudoconsole apart from the one refit the new size makes, and the agent would repaint twice.
 */
export const changesCells = (settings: { fontFamily?: unknown; fontSize?: unknown }): boolean =>
  typeof settings.fontSize === 'number' || typeof settings.fontFamily === 'string';

/** A CSS color's red, green, blue and alpha, from #rrggbb, rgb() or rgba() as the browser writes them; null for anything else. */
export const channels = (color: string): [number, number, number, number] | null => {
  const hex = /^#([0-9a-f]{2})([0-9a-f]{2})([0-9a-f]{2})$/i.exec(color);
  if (hex) return [parseInt(hex[1]!, 16), parseInt(hex[2]!, 16), parseInt(hex[3]!, 16), 1];
  const rgb = /^rgba?\(\s*([\d.]+)[,\s]+([\d.]+)[,\s]+([\d.]+)(?:\s*[,/]\s*([\d.]+))?\s*\)$/i.exec(color);
  return rgb ? [Number(rgb[1]), Number(rgb[2]), Number(rgb[3]), rgb[4] === undefined ? 1 : Number(rgb[4])] : null;
};

/** The color as #rrggbb, whatever its alpha; null when it cannot be read. */
const solid = (color: string): string | null => {
  const parts = channels(color);
  return parts && '#' + parts.slice(0, 3).map(part => Math.round(part).toString(16).padStart(2, '0')).join('');
};

/**
 * Follows the color xterm paints its screen in, the theme's or a program's (OSC 11, until OSC 111 takes it back); to be called
 * whenever the screen's style changes. See-through, each color is taken for the page and the screen left clear; solid again,
 * the screen gets the last one back. Either way `own` hears of a color other than the theme's, as #rrggbb without the
 * opacity, and null once the theme's is back; each once.
 */
export const followScreen = (screen: { backgroundColor: string }, page: {
  seeThrough(): boolean;
  theme(): string;
  taken(color: string): void;
  own(color: string | null): void;
}): () => void => {
  let last: string | null = null;
  let told: string | null = null;
  return () => {
    const painted = screen.backgroundColor;
    if (page.seeThrough()) {
      if (painted !== 'transparent' && channels(painted)) {
        last = painted;
        screen.backgroundColor = 'transparent';
        page.taken(painted);
      }
    } else if (painted === 'transparent') screen.backgroundColor = last ?? page.theme();
    const shown = solid(page.seeThrough() ? last ?? page.theme() : screen.backgroundColor);
    const own = shown === solid(page.theme()) ? null : shown;
    if (own === told) return;
    told = own;
    page.own(own);
  };
};
