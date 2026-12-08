import { useEffect, useState } from 'react';

// A small hash router: #/path?query. No router library.
export type Route =
  | { name: 'overview' }
  | { name: 'access' }
  | { name: 'projects' }
  | { name: 'project'; id: string }
  | { name: 'new' }
  | { name: 'usage' }
  | { name: 'not-found'; path: string };

export function parse(hash: string): Route {
  const path = (hash.replace(/^#/, '') || '/').split('?')[0];
  const parts = path.split('/').filter(Boolean);
  if (parts.length === 0) return { name: 'overview' };
  const [first, second] = parts;
  if (parts.length === 1 && first === 'access') return { name: 'access' };
  if (parts.length === 1 && first === 'projects') return { name: 'projects' };
  if (parts.length === 1 && first === 'usage') return { name: 'usage' };
  if (parts.length === 2 && first === 'projects') return second === 'new' ? { name: 'new' } : { name: 'project', id: decodeURIComponent(second) };
  return { name: 'not-found', path };
}

export function useRoute(): Route {
  const [route, setRoute] = useState(() => parse(window.location.hash));
  useEffect(() => {
    const onChange = () => {
      setRoute(parse(window.location.hash));
      window.scrollTo(0, 0);
    };
    window.addEventListener('hashchange', onChange);
    return () => window.removeEventListener('hashchange', onChange);
  }, []);
  return route;
}

export function go(href: string): void {
  window.location.hash = href.replace(/^#/, '');
}
