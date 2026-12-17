import { useEffect } from 'react';
import { loadOrder } from '../api/client';

export function App() {
  const cache = new Map<string, string>();
  cache.get('/api/not-a-call');
  useEffect(() => { void loadOrder('1'); }, []);
  return <p>Don't panic</p>;
}
