// displayName → project id, the same rule as `pks ai project create` (and the kit's slug vectors):
// trim, lower-case, æ→ae ø→oe å→aa ß→ss, NFKD without combining marks, runs of anything else → "-",
// trim "-", at most 63 characters. Null when nothing is left.
const ID = /^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$/;

export function slug(displayName: string): string | null {
  let s = displayName.trim().toLowerCase();
  s = s.replace(/æ/g, 'ae').replace(/ø/g, 'oe').replace(/å/g, 'aa').replace(/ß/g, 'ss');
  s = s.normalize('NFKD').replace(/\p{Mn}/gu, '');
  s = s.replace(/[^a-z0-9]+/g, '-').replace(/^-+|-+$/g, '');
  s = s.slice(0, 63).replace(/^-+|-+$/g, '');
  return s && ID.test(s) ? s : null;
}

export const isId = (s: string) => ID.test(s);
