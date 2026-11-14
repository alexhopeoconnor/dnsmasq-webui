/**
 * Native HTML <dialog> helpers (showModal / close / close event).
 * Used by SettingsModal and AppLogsFiltersModal. Loaded as ES module for IJSObjectReference disposal.
 */

const managedDialogs = new WeakMap();
const disposedDialogs = new WeakSet();

const focusableSelector = [
  'a[href]',
  'button:not([disabled])',
  'input:not([disabled]):not([type="hidden"])',
  'select:not([disabled])',
  'textarea:not([disabled])',
  '[tabindex]:not([tabindex="-1"])',
].join(',');

function isVisible(element) {
  return typeof element.getClientRects === 'function' && element.getClientRects().length > 0;
}

function tabbableElements(dialogElement) {
  return Array.from(dialogElement.querySelectorAll(focusableSelector))
    .filter(element => !element.hasAttribute('disabled') && isVisible(element));
}

function findInitialFocus(dialogElement) {
  const explicit = dialogElement.querySelector('[data-modal-initial-focus]');
  if (explicit && isVisible(explicit)) return explicit;

  const safe = tabbableElements(dialogElement).find(element =>
    !element.hasAttribute('data-modal-primary') && !element.hasAttribute('data-modal-destructive'));
  return safe || dialogElement;
}

function focusDialogTarget(dialogElement, force) {
  if (!dialogElement || !dialogElement.open) return;
  if (!force && dialogElement.contains(document.activeElement)) return;

  const target = findInitialFocus(dialogElement);
  try {
    target.focus({ preventScroll: true });
  } catch {
    // A render can remove the target between selection and focus; the next mutation retries.
  }
}

function scheduleFocusContainment(state) {
  if (state.disposed || state.containmentScheduled) return;

  state.containmentScheduled = true;
  const contain = () => {
    state.containmentScheduled = false;
    if (state.disposed || !state.dialog.open) return;
    focusDialogTarget(state.dialog, false);
  };

  if (typeof requestAnimationFrame === 'function') {
    requestAnimationFrame(contain);
  } else {
    queueMicrotask(contain);
  }
}

function handleTab(event, state) {
  const dialogElement = state.dialog;
  if (!dialogElement.open) return;

  const tabbables = tabbableElements(dialogElement);
  const active = document.activeElement;

  if (tabbables.length === 0) {
    // Busy states can disable every control. Keep focus on the dialog's safe
    // target instead of letting the browser move it outside the top layer.
    event.preventDefault();
    focusDialogTarget(dialogElement, true);
    return;
  }

  const index = tabbables.indexOf(active);
  if (index === -1) {
    event.preventDefault();
    const target = event.shiftKey ? tabbables[tabbables.length - 1] : tabbables[0];
    try {
      target.focus({ preventScroll: true });
    } catch {
      // The next focus event or mutation retries containment.
    }
    return;
  }

  if (event.shiftKey && index === 0) {
    event.preventDefault();
    tabbables[tabbables.length - 1].focus({ preventScroll: true });
  } else if (!event.shiftKey && index === tabbables.length - 1) {
    event.preventDefault();
    tabbables[0].focus({ preventScroll: true });
  }
}

function requestDismiss(state) {
  if (state.disposed || !state.dialog.open || state.dismissPending || !state.dotNetRef) return;

  state.dismissPending = true;
  try {
    Promise.resolve(state.dotNetRef.invokeMethodAsync('OnDismissRequestedAsync'))
      .catch(error => {
        // Teardown can reject after disposal or a circuit disconnect; that path is
        // expected. Any other dismissal failure stays visible for diagnosis while
        // the dialog remains open.
        if (!state.disposed) {
          console.error('Managed dialog dismissal request failed.', error);
        }
      })
      .finally(() => {
        state.dismissPending = false;
      });
  } catch (error) {
    state.dismissPending = false;
    if (!state.disposed) {
      console.error('Managed dialog dismissal request failed.', error);
    }
  }
}

function handleKeyDown(event, state) {
  if (state.disposed || !state.dialog.open) return;

  if (event.key === 'Escape') {
    // Prevent the native cancel/close path and any page-level Escape handler.
    // The parent's current dismissal policy decides whether anything closes.
    event.preventDefault();
    event.stopPropagation();
    requestDismiss(state);
    return;
  }

  if (event.key === 'Tab') {
    handleTab(event, state);
  }
}

function handleClick(event, state) {
  if (state.disposed || !state.dialog.open || event.target !== state.dialog) return;

  // A backdrop click targets the dialog element itself. Clicks inside its
  // rectangle are padding/content clicks and must not dismiss the dialog.
  const rect = state.dialog.getBoundingClientRect();
  const outside = event.clientX < rect.left
    || event.clientX > rect.right
    || event.clientY < rect.top
    || event.clientY > rect.bottom;
  if (!outside) return;

  requestDismiss(state);
}

function focusFallback() {
  const candidate = document.querySelector('[data-modal-focus-fallback]')
    || document.querySelector('main, [role="main"]');
  if (!candidate) return;

  let addedTabIndex = false;
  if (!candidate.hasAttribute('tabindex')) {
    candidate.setAttribute('tabindex', '-1');
    addedTabIndex = true;
  }

  try {
    candidate.focus({ preventScroll: true });
  } catch {
    // The fallback may disappear during navigation.
  }

  if (addedTabIndex) {
    candidate.addEventListener('blur', () => candidate.removeAttribute('tabindex'), { once: true });
  }
}

function restoreFocus(state) {
  if (state.focusRestored) return;
  state.focusRestored = true;

  const opener = state.opener;
  if (opener && opener.isConnected && !opener.disabled && typeof opener.focus === 'function') {
    try {
      opener.focus({ preventScroll: true });
      return;
    } catch {
      // Fall through to a stable page-level fallback.
    }
  }

  focusFallback();
}

function detachListeners(dialogElement, state) {
  dialogElement.removeEventListener('cancel', state.onCancel);
  dialogElement.removeEventListener('keydown', state.onKeyDown);
  dialogElement.removeEventListener('click', state.onClick);
  dialogElement.removeEventListener('focusout', state.onFocusOut);
  dialogElement.removeEventListener('close', state.onClose);

  if (state.observer) {
    state.observer.disconnect();
    state.observer = null;
  }

  if (state.connectionObserver) {
    state.connectionObserver.disconnect();
    state.connectionObserver = null;
  }
}

function teardownDetached(state) {
  if (state.disposed) return;

  state.disposed = true;
  managedDialogs.delete(state.dialog);
  disposedDialogs.add(state.dialog);
  detachListeners(state.dialog, state);
  restoreFocus(state);
  state.dotNetRef = null;
}

function disposeDialog(dialogElement) {
  if (!dialogElement) return;

  const state = managedDialogs.get(dialogElement);
  managedDialogs.delete(dialogElement);
  disposedDialogs.add(dialogElement);
  if (!state) return;

  // Detach every listener before the .NET reference can be disposed.
  state.disposed = true;
  detachListeners(dialogElement, state);

  if (dialogElement.open) {
    try {
      dialogElement.close();
    } catch {
      // The element may already be detached; its listeners are gone either way.
    }
  }

  restoreFocus(state);
  state.dotNetRef = null;
}

// ---------------------------------------------------------------------------
// Legacy helpers used by SettingsModal and AppLogsFiltersModal.
// ---------------------------------------------------------------------------

export function initDialog(dialogElement, dotNetRef) {
  if (!dialogElement) return;
  dialogElement.addEventListener('close', function handler() {
    // Ignore errors on page refresh/unload when the Blazor circuit is already gone
    dotNetRef.invokeMethodAsync('OnDialogClosed', dialogElement.returnValue ?? '').catch(() => {});
  });
}

export function showModal(dialogElement) {
  if (dialogElement && !dialogElement.open) {
    dialogElement.showModal();
  }
}

export function closeModal(dialogElement) {
  if (dialogElement && dialogElement.open) {
    dialogElement.close();
  }
}

/** Returns true if the user clicked OK, false if Cancel. */
export function confirmMessage(message) {
  return window.confirm(message);
}

// ---------------------------------------------------------------------------
// Managed dialog lifecycle used by NativeModal.
// ---------------------------------------------------------------------------

export function initManagedDialog(dialogElement, dotNetRef) {
  if (!dialogElement || disposedDialogs.has(dialogElement)) return;

  let state = managedDialogs.get(dialogElement);
  if (state) {
    state.dotNetRef = dotNetRef;
    return;
  }

  state = {
    dialog: dialogElement,
    dotNetRef,
    opener: null,
    disposed: false,
    dismissPending: false,
    containmentScheduled: false,
    focusRestored: false,
    observer: null,
    connectionObserver: null,
    onCancel: null,
    onKeyDown: null,
    onClick: null,
    onFocusOut: null,
    onClose: null,
  };

  state.onCancel = event => {
    event.preventDefault();
    event.stopPropagation();
    requestDismiss(state);
  };
  state.onKeyDown = event => handleKeyDown(event, state);
  state.onClick = event => handleClick(event, state);
  state.onFocusOut = () => scheduleFocusContainment(state);
  state.onClose = () => restoreFocus(state);

  dialogElement.addEventListener('cancel', state.onCancel);
  dialogElement.addEventListener('keydown', state.onKeyDown);
  dialogElement.addEventListener('click', state.onClick);
  dialogElement.addEventListener('focusout', state.onFocusOut);
  dialogElement.addEventListener('close', state.onClose);

  if (typeof MutationObserver === 'function') {
    // Content transitions (for example replacing the focused Save button with a
    // busy spinner) can drop focus to the document body without firing focusout.
    state.observer = new MutationObserver(() => scheduleFocusContainment(state));
    state.observer.observe(dialogElement, {
      childList: true,
      subtree: true,
      attributes: true,
    });
  }

  managedDialogs.set(dialogElement, state);
}

export function showManagedDialog(dialogElement) {
  const state = managedDialogs.get(dialogElement);
  if (!state || state.disposed) return;

  const active = document.activeElement;
  if (!state.opener
      && active
      && active !== document.body
      && active !== dialogElement
      && !dialogElement.contains(active)) {
    state.opener = active;
  }

  state.focusRestored = false;
  if (!dialogElement.open) {
    dialogElement.showModal();
  }

  if (!state.connectionObserver
      && typeof MutationObserver === 'function'
      && document.body) {
    // If Blazor removes the dialog before a JS teardown call can run, restore
    // focus and drop the trap from the browser side. The detached element
    // cannot receive keyboard events, but the opener should still be restored.
    state.connectionObserver = new MutationObserver(() => {
      if (!dialogElement.isConnected) teardownDetached(state);
    });
    state.connectionObserver.observe(document.body, { childList: true, subtree: true });
  }

  focusDialogTarget(dialogElement, true);
}

export function disposeManagedDialog(dialogElement) {
  disposeDialog(dialogElement);
}
