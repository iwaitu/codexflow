import * as Dialog from '@radix-ui/react-dialog';
import React, { useState } from 'react';
import { useI18n } from '../lib/i18n';

export function CloneRepositoryDialog({ onClose, onClone }: {
  onClose: () => void;
  onClone: (url: string, path: string) => Promise<void>;
}) {
  const { t } = useI18n();
  const [url, setUrl] = useState('');
  const [path, setPath] = useState('');
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);

  const chooseDestination = async () => {
    setError('');
    try {
      const folder = await window.codexflow.pickFolder();
      if (folder) setPath(folder);
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure));
    }
  };

  const submit = async (event: React.FormEvent<HTMLFormElement>) => {
    event.preventDefault();
    if (!url.trim() || !path || busy) return;
    setBusy(true);
    setError('');
    try {
      await onClone(url.trim(), path);
      onClose();
    } catch (failure) {
      setError(failure instanceof Error ? failure.message : String(failure));
    } finally {
      setBusy(false);
    }
  };

  return (
    <Dialog.Root open onOpenChange={(open) => { if (!open && !busy) onClose(); }}>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 z-50 bg-black/60" />
        <Dialog.Content aria-describedby={undefined} className="fixed top-1/2 left-1/2 z-50 w-[min(28rem,calc(100%-2rem))] -translate-x-1/2 -translate-y-1/2 rounded-xl border border-slate-700 bg-slate-900 p-5 text-slate-100 shadow-xl">
          <Dialog.Title className="mb-4 text-base font-semibold">{t('sidebar.cloneRepository')}</Dialog.Title>
          <form onSubmit={(event) => void submit(event)} aria-busy={busy} className="space-y-3 text-sm">
            <label className="flex flex-col gap-2">
              <span>{t('clone.url')}</span>
              <span className="flex min-h-14 items-center rounded-lg border border-slate-700 bg-slate-950 px-3 py-2 focus-within:border-sky-300 focus-within:ring-1 focus-within:ring-sky-300">
                <input
                  type="url"
                  required
                  value={url}
                  disabled={busy}
                  spellCheck={false}
                  onChange={(event) => setUrl(event.target.value)}
                  placeholder="https://github.com/owner/repo.git"
                  className="block min-h-8 min-w-0 flex-1 appearance-none border-0 bg-transparent p-0 text-base leading-7 text-slate-100 outline-none placeholder:text-slate-400"
                />
              </span>
            </label>
            <button type="button" disabled={busy} onClick={() => void chooseDestination()} className="rounded-lg border border-slate-700 px-3 py-2 hover:bg-slate-800">
              {t('clone.destination')}
            </button>
            {path && <p className="break-all text-slate-300">{path}</p>}
            {error && <p role="alert" className="break-words text-rose-300">{error}</p>}
            <div className="flex justify-end gap-2">
              <Dialog.Close disabled={busy} className="rounded-lg px-3 py-2 hover:bg-slate-800 disabled:opacity-40">{t('settings.cancel')}</Dialog.Close>
              <button type="submit" disabled={busy || !url.trim() || !path} className="rounded-lg bg-indigo-600 px-3 py-2 hover:bg-indigo-500 disabled:opacity-40">
                {t(busy ? 'clone.running' : 'clone.submit')}
              </button>
            </div>
          </form>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
