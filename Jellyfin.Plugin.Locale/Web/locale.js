// Language pickers: one in each user's display settings, and one per user on the plugin's admin page.
// The admin page also has the names of libraries, collections and genres.
// Also the letters next to a list, in the alphabet of the user's language.
(() => {
  // The id can come from the page's address, so it is encoded: a link must not be able to point this at another part of the server.
  const url = userId => ApiClient.getUrl(`Locale/Users/${encodeURIComponent(userId)}/Language`);
  let languages;

  // Only the codes TMDb knows; the same rule as in LocaleController.
  const loadLanguages = () => languages ??= ApiClient.getCultures().then(list => {
    const seen = new Map();
    for (const c of list) {
      const code = (c.TwoLetterISOLanguageName || '').toLowerCase();
      if (/^[a-z]{2}(-([a-z]{2}|419))?$/.test(code) && !seen.has(code)) seen.set(code, c.DisplayName);
    }
    return [...seen].sort((a, b) => a[1].localeCompare(b[1]));
  }).catch(err => { languages = null; throw err; });

  async function addPicker(parent, before, userId, label, onSaved) {
    const box = document.createElement('div');
    box.className = 'selectContainer localePicker';
    box.style.cssText = 'max-width: 54em; margin: 1em auto 1.8em'; // as wide as the web client's forms
    box.innerHTML = '<select is="emby-select"></select><div class="fieldDescription" role="status"></div>';
    const select = box.querySelector('select');
    const status = box.querySelector('[role=status]');
    select.setAttribute('label', label);
    select.setAttribute('aria-label', label);
    select.disabled = true;
    parent.insertBefore(box, before);

    try {
      const [list, current] = await Promise.all([loadLanguages(), ApiClient.getJSON(url(userId))]);
      select.add(new Option("Use library's language", ''));
      for (const [code, name] of list) select.add(new Option(name, code));
      select.value = current.Language;
      select.disabled = false;
    } catch (err) {
      console.error('[locale] could not load the language', err);
      status.textContent = 'Could not load the language.';
      return;
    }

    let saved = select.value;
    select.addEventListener('change', async () => {
      try {
        await ApiClient.ajax({ type: 'POST', url: `${url(userId)}?language=${encodeURIComponent(select.value)}` });
        saved = select.value;
        lettersUser = null;
        // The web client reuses responses for a minute, and new translations have to be downloaded first.
        status.textContent = 'Saved. It can take a few minutes until everything is in the new language.';
        onSaved?.();
      } catch (err) {
        console.error('[locale] could not save the language', err);
        select.value = saved;
        status.textContent = 'Could not save the language.';
      }
    });
  }

  /** Text boxes for the names of libraries, collections and genres, per language in use. Empty ones show the automatic name. */
  async function fillNames(parent) {
    try {
      const [list, names] = await Promise.all([loadLanguages(), ApiClient.getJSON(ApiClient.getUrl('Locale/Names'))]);
      parent.textContent = '';
      for (const { Language: language, Items: items } of names) {
        const title = document.createElement('h2');
        title.textContent = `Library, collection and genre names: ${new Map(list).get(language) ?? language}`;
        const help = document.createElement('p');
        help.textContent = 'The grey text is the automatic name. Type another one to use that instead, or clear it to go back.';
        parent.append(title, help);
        for (const item of items) parent.append(nameBox(item, language));
      }
    } catch (err) {
      console.error('[locale] could not load the names', err);
      parent.textContent = 'Could not load the names.';
    }
  }

  async function setUpPosters(box, status) {
    const address = ApiClient.getUrl('Locale/Posters');
    try {
      box.checked = (await ApiClient.getJSON(address)).Enabled;
      box.disabled = false;
    } catch (err) {
      console.error('[locale] could not load the poster setting', err);
      return;
    }
    box.addEventListener('change', async () => {
      try {
        await ApiClient.ajax({ type: 'POST', url: `${address}?enabled=${box.checked}` });
        status.textContent = box.checked ? 'Saved. Posters appear as they are downloaded.' : 'Saved.';
      } catch (err) {
        console.error('[locale] could not save the poster setting', err);
        box.checked = !box.checked;
        status.textContent = 'Could not save the setting.';
      }
    });
  }

  function nameBox(item, language) {
    const box = document.createElement('div');
    box.className = 'inputContainer';
    box.innerHTML = '<input is="emby-input" type="text" autocomplete="off"><div class="fieldDescription" role="status"></div>';
    const input = box.querySelector('input');
    const status = box.querySelector('[role=status]');
    input.setAttribute('label', item.Name + (item.Kind ? ` (${item.Kind})` : ''));
    input.setAttribute('aria-label', item.Name);
    input.placeholder = item.Automatic ?? item.Name;
    input.value = item.Custom ?? '';
    input.addEventListener('change', async () => {
      try {
        await ApiClient.ajax({ type: 'POST', url: ApiClient.getUrl(`Locale/Names/${item.Id}`, { language, name: input.value.trim() }) });
        status.textContent = 'Saved.';
      } catch (err) {
        console.error('[locale] could not save the name', err);
        status.textContent = 'Could not save the name.';
      }
    });
    return box;
  }

  let lettersUser, letters = [];

  /** Reads the signed-in user's alphabet once, and again for another user or language. */
  function loadLetters() {
    const userId = ApiClient.getCurrentUserId();
    if (lettersUser === userId) return;
    lettersUser = userId;
    letters = [];
    ApiClient.getJSON(url(userId)).then(user => {
      if (lettersUser !== userId || !user.Letters) return;
      letters = ['#', ...user.Letters];
      check();
    }).catch(err => console.error('[locale] could not load the letters', err));
  }

  /** Only these lists are sorted by the translated titles. Music, for example, keeps A to Z. */
  const isTranslatedList = strip => {
    const page = strip.closest('.pageTabContent, .page') ?? document;
    return /^(Movie|Series|BoxSet)$/.test(page.querySelector('.itemsContainer [data-type]')?.dataset.type);
  };

  /** Some alphabets are longer than A to Z, so in a low window the letters move closer together. `used` is what the page's bars take. */
  function fitHeight(button, height, used) {
    button.style.cssText = `padding-top: 0; padding-bottom: 0; line-height: 1; height: min(${height}px, (100vh - ${used}px) / ${letters.length})`;
  }

  function replaceLetters() {
    if (!letters.length) return;

    // The web client's older layout reads the letter from the button that was clicked.
    for (const row of document.querySelectorAll('.alphaPicker .alphaPickerRow-vertical:not([data-locale])')) {
      const first = row.querySelector('.alphaPickerButton');
      if (!first || !isTranslatedList(row)) continue;
      row.dataset.locale = '1';
      row.replaceChildren(...letters.map(letter => {
        const button = first.cloneNode();
        button.classList.remove('alphaPickerButton-selected');
        button.dataset.value = button.textContent = letter;
        fitHeight(button, 23, 205);
        return button;
      }));
    }

    // The newer layout is drawn by React, so its own buttons are hidden and ours tell it what was picked.
    for (const group of document.querySelectorAll('.alphaPicker-fixed-right .MuiToggleButtonGroup-root:not(.localeLetters)')) {
      let ours = group.parentElement.querySelector('.localeLetters');
      const picker = isTranslatedList(group) && reactPicker(group);
      if (!picker) {
        // While a list loads, or when a letter has no titles, there is nothing to go by.
        if (ours && group.closest('.page')?.querySelector('.itemsContainer [data-type]')) {
          ours.remove();
          group.style.display = '';
        }
        if (!ours?.isConnected) continue;
      }
      if (!ours) {
        const first = group.querySelector('button');
        ours = group.cloneNode();
        ours.classList.add('localeLetters');
        ours.append(...letters.map(letter => {
          const button = first.cloneNode();
          button.value = button.textContent = letter;
          fitHeight(button, 25, 152);
          button.addEventListener('click', event => {
            const current = reactPicker(group);
            current?.onChange(event, current.value === letter ? null : letter);
          });
          return button;
        }));
        group.style.display = 'none';
        group.after(ours);
      }
      const value = reactPicker(group)?.value;
      for (const button of ours.children) {
        const selected = button.value === value;
        button.classList.toggle('Mui-selected', selected);
        button.setAttribute('aria-pressed', selected);
      }
    }
  }

  /** Finds the value and change handler that React gave to a group of buttons. Null leaves the web client's own letters. */
  function reactPicker(group) {
    let fiber = group[Object.keys(group).find(key => key.startsWith('__reactFiber$'))];
    for (let i = 0; fiber && i < 10; i++, fiber = fiber.return) {
      const props = fiber.memoizedProps;
      if (props?.exclusive && typeof props.onChange === 'function') return props;
    }
    return null;
  }

  function check() {
    if (!window.ApiClient?.getCurrentUserId()) return;

    loadLetters();
    replaceLetters();

    // The form is drawn after the page, and drawing it clears what is in the container before that.
    for (const form of document.querySelectorAll('#displayPreferencesPage .settingsContainer > form')) {
      const parent = form.parentElement;
      if (parent.querySelector('.localePicker')) continue;
      const userId = new URLSearchParams(location.hash.split('?')[1]).get('userId') || ApiClient.getCurrentUserId();
      addPicker(parent, form, userId, 'Titles and descriptions language');
    }

    const users = document.querySelector('#localeConfigPage .localeUsers:not([data-filled])');
    if (users) {
      users.dataset.filled = '1';
      const names = document.querySelector('#localeConfigPage .localeNames');
      fillNames(names);
      setUpPosters(document.querySelector('#localeConfigPage .localePosters'), document.querySelector('#localeConfigPage .localePostersStatus'));
      ApiClient.getUsers()
        .then(list => list.forEach(u => addPicker(users, null, u.Id, u.Name, () => fillNames(names))))
        .catch(err => {
          console.error('[locale] could not load the users', err);
          users.textContent = 'Could not load the users.';
        });
    }
  }

  let queued = false;
  new MutationObserver(() => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => { queued = false; check(); });
  }).observe(document.documentElement, { childList: true, subtree: true });
})();
