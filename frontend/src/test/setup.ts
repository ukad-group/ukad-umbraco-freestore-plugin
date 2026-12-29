/**
 * Test Setup
 *
 * Configures testing environment.
 */

import '@testing-library/jest-dom';

// Tests use the real .NET API on localhost:5180
// If tests need mocking, consider using vitest's mocking capabilities

// Node 25+ ships an experimental global `localStorage` that is undefined unless `--localstorage-file`
// is passed. It shadows happy-dom's implementation, so anything touching storage (zustand `persist`
// in the auth store) throws "Cannot read properties of undefined (reading 'setItem')". CI's `lts/*`
// Node picked this up. Install a plain in-memory Storage so tests behave the same on every Node version.
class MemoryStorage implements Storage {
  private data = new Map<string, string>();
  get length() {
    return this.data.size;
  }
  clear() {
    this.data.clear();
  }
  getItem(key: string) {
    return this.data.has(key) ? this.data.get(key)! : null;
  }
  key(index: number) {
    return Array.from(this.data.keys())[index] ?? null;
  }
  removeItem(key: string) {
    this.data.delete(key);
  }
  setItem(key: string, value: string) {
    this.data.set(key, String(value));
  }
}

for (const name of ['localStorage', 'sessionStorage'] as const) {
  Object.defineProperty(globalThis, name, {
    value: new MemoryStorage(),
    configurable: true,
    writable: true,
  });
}
