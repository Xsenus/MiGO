/* Local, progressively enhanced pickers. No network, untrusted markup or fixture-specific logic. */
(() => {
  "use strict";

  const registry = new WeakMap();
  const selector = "select[data-migo-select], input[type=date][data-migo-date], input[list][data-migo-combo]";
  let counter = 0;
  let closePopup = null;
  const id = () => "migo-picker-" + (++counter);
  const blocked = field => field.matches(":disabled") || field.readOnly === true;
  function element(tag, className, content) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (content !== undefined) node.textContent = content;
    return node;
  }
  const paths = {
    down: "m6 9 6 6 6-6", left: "m14.5 6-6 6 6 6", right: "m9.5 6 6 6-6 6",
    check: "m5 12 4 4 10-10", close: "m6 6 12 12M18 6 6 18",
    calendar: "M8 3v4m8-4v4M4 10h16M5 5h14a1 1 0 0 1 1 1v14a1 1 0 0 1-1 1H5a1 1 0 0 1-1-1V6a1 1 0 0 1 1-1Z",
  };
  function icon(kind) {
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns, "svg");
    const path = document.createElementNS(ns, "path");
    svg.setAttribute("viewBox", "0 0 24 24");
    svg.setAttribute("aria-hidden", "true");
    svg.setAttribute("focusable", "false");
    svg.classList.add("mp-icon");
    path.setAttribute("d", paths[kind]);
    svg.append(path);
    return svg;
  }

  function labelText(node) {
    const clone = node.cloneNode(true);
    clone.querySelectorAll("input, select, button, [aria-hidden=true], .mp-control").forEach(child => child.remove());
    return clone.textContent.replace(/\s+/g, " ").trim();
  }
  function nameOf(field, fallback) {
    const references = (field.getAttribute("aria-labelledby") || "").trim().split(/\s+/)
      .map(ref => document.getElementById(ref)).filter(Boolean).map(labelText).join(" ").trim();
    return references || field.getAttribute("aria-label")?.trim()
      || [...(field.labels || [])].map(labelText).filter(Boolean).join(" ") || field.title || fallback;
  }
  function dispatch(field) {
    field.dispatchEvent(new Event("input", { bubbles:true }));
    field.dispatchEvent(new Event("change", { bubbles:true }));
  }
  function observe(field, refresh, attributes) {
    const observer = new MutationObserver(refresh);
    observer.observe(field, { attributes:true, subtree:field.tagName === "SELECT",
      childList:field.tagName === "SELECT", characterData:field.tagName === "SELECT", attributeFilter:attributes });
    for (let fieldset = field.closest("fieldset"); fieldset; fieldset = fieldset.parentElement.closest("fieldset")) {
      observer.observe(fieldset, { attributes:true, attributeFilter:["disabled"] });
    }
    field.addEventListener("change", refresh);
    field.addEventListener("input", refresh);
    field.form?.addEventListener("reset", () => setTimeout(refresh, 0));
    registry.set(field, refresh);
  }

  /* Keep the form control (including its id, submission value, constraints and labels). */
  function standIn(field, wrapper, trigger, fallback) {
    const labels = [...field.labels];
    const focus = () => trigger.focus({ preventScroll:true });
    const activate = event => {
      if (event.defaultPrevented || blocked(field) || wrapper.contains(event.target)
          || (event.target.closest("a,button,input,select,textarea") && event.target !== field)) return;
      event.preventDefault();
      trigger.click();
    };
    for (const label of labels) label.addEventListener("click", activate);
    field.before(wrapper);
    field.classList.add("mp-source");
    field.tabIndex = -1;
    field.setAttribute("aria-hidden", "true");
    field.addEventListener("focus", focus);
    field.addEventListener("invalid", () => { sync(); focus(); });
    function sync(suffix = "") {
      trigger.tabIndex = field.matches(":disabled") ? -1 : 0;
      trigger.setAttribute("aria-disabled", String(blocked(field)));
      trigger.setAttribute("aria-label", nameOf(field, fallback) + suffix);
      for (const attr of ["aria-describedby","aria-invalid"]) {
        if (field.hasAttribute(attr)) trigger.setAttribute(attr, field.getAttribute(attr));
        else trigger.removeAttribute(attr);
      }
    }
    return sync;
  }

  function connectList(field, editable, datalist) {
    const wrapper = element("span", "mp-control" + (editable ? " mp-editable" : ""));
    const trigger = editable ? field : element("span", "mp-trigger");
    const display = element("span", "mp-value");
    const popup = element("div", "mp-popup");
    popup.hidden = true;
    if (typeof popup.showPopover === "function") popup.setAttribute("popover", "manual");
    const choices = element("div", "mp-options");
    choices.id = id();
    choices.setAttribute("role", "listbox");
    const empty = element("div", "mp-empty");
    empty.setAttribute("role", "status");
    popup.append(choices, empty);
    if (editable) {
      field.before(wrapper);
      wrapper.append(field, icon("down"), popup);
      field.classList.add("mp-input");
      field.removeAttribute("list"); // Не показываем одновременно системный и оформленный список.
      field.setAttribute("aria-autocomplete", "list");
      if (!field.hasAttribute("autocomplete")) field.setAttribute("autocomplete", "off");
    } else {
      trigger.append(display, icon("down"));
      wrapper.append(trigger, popup);
    }
    const syncStandIn = editable ? null : standIn(field, wrapper, trigger, "Выбрать значение");
    trigger.setAttribute("role", "combobox");
    trigger.setAttribute("aria-haspopup", "listbox");
    trigger.setAttribute("aria-expanded", "false");
    trigger.setAttribute("aria-controls", choices.id);
    let open = false;
    let query = "";
    let lastSearch = "";
    let filtered = [];
    let active = -1;
    let typed = "";
    let lastType = 0;
    let notifying = false;

    // The native list attribute is removed. Resolve its original binding again
    // even on synchronous Enter/click, before mutations have been delivered.
    const sourceId = datalist?.id;
    let observed, parent;
    const sourceObserver = editable ? new MutationObserver(records => {
      if (open && (source() !== observed || records.some(record => record.target !== parent))) render(true);
    }) : null;
    function source() {
      const current = field.getRootNode().getElementById?.(sourceId);
      return current?.tagName === "DATALIST" ? current : null;
    }
    function options() {
      const list = editable ? source() : null;
      if (open && editable && (list !== observed || (list && list.parentNode !== parent))) {
        sourceObserver.disconnect();
        observed = list;
        // Only watch direct replacements next to this list while it is open.
        // Keep watching the same parent if removal and insertion are separate.
        parent = list?.parentNode ?? parent;
        if (parent) sourceObserver.observe(parent, { childList:true });
        if (list) sourceObserver.observe(list, { subtree:true, childList:true, characterData:true,
          attributes:true, attributeFilter:["id","value","label","disabled","hidden"] });
      }
      // Firefox omits disabled options from datalist.options. Render the same
      // disabled rows in every engine and keep them out of keyboard navigation.
      const collection = editable ? list?.querySelectorAll("option") ?? [] : field.options;
      return Array.from(collection, (item,index) => ({
        list, source:item, index, value:item.value, label:(item.label || item.textContent).trim() || item.value,
        disabled:item.disabled || !!item.closest("optgroup[disabled]"),
        hidden:item.hidden || !!item.closest("optgroup[hidden]"),
      })).filter(item => !item.hidden);
    }
    const sameSuggestion = (a,b) => a.list === b.list && a.source === b.source && a.value === b.value && a.label === b.label;
    const normalize = value => value.toLocaleLowerCase("ru").replace(/ё/g,"е").trim();
    const selected = item => editable ? !!field.value && item.value === field.value : item.index === field.selectedIndex;
    const first = () => filtered.findIndex(item => !item.disabled);
    const last = () => filtered.map(item => !item.disabled).lastIndexOf(true);

    function setActive(index) {
      if (active >= 0) choices.children[active]?.removeAttribute("data-active");
      active = index;
      const node = choices.children[index];
      if (!node) {
        trigger.removeAttribute("aria-activedescendant");
        return;
      }
      trigger.setAttribute("aria-activedescendant", node.id);
      node.setAttribute("data-active", "");
      const top = node.offsetTop;
      if (top < popup.scrollTop) popup.scrollTop = top;
      if (top + node.offsetHeight > popup.scrollTop + popup.clientHeight) {
        popup.scrollTop = top + node.offsetHeight - popup.clientHeight;
      }
    }

    function render(preserveActiveOnly = false) {
      const term = normalize(query);
      const previous = filtered[active];
      filtered = options().filter(item => !term || normalize(item.label).includes(term) || normalize(item.value).includes(term));
      const rows = filtered.map((item,index) => {
        const option = element("div", "mp-option");
        option.id = choices.id + "-" + index;
        option.dataset.index = index;
        option.setAttribute("role", "option");
        option.setAttribute("aria-selected", String(selected(item)));
        if (item.disabled) option.setAttribute("aria-disabled", "true");
        option.append(element("span", "mp-option-title", item.label), icon("check"));
        return option;
      });
      choices.replaceChildren(...rows);
      empty.hidden = !!filtered.length;
      empty.textContent = filtered.length ? "" : "Ничего не найдено";
      active = -1;
      const restored = previous ? filtered.findIndex(item => !item.disabled
        && (editable ? sameSuggestion(item,previous) : item.index === previous.index)) : -1;
      const preferred = filtered.findIndex(item => selected(item) && !item.disabled);
      position();
      // A replacement row must not inherit the old keyboard selection.
      if (open) setActive(preserveActiveOnly || restored >= 0 ? restored : preferred >= 0 ? preferred : editable && !term ? -1 : first());
    }
    function position() {
      if (!open) return;
      const rect = trigger.getBoundingClientRect();
      const viewport = window.visualViewport;
      const gutter = 8, gap = 6;
      const x = viewport?.offsetLeft || 0;
      const y = viewport?.offsetTop || 0;
      const w = viewport?.width || document.documentElement.clientWidth;
      const h = viewport?.height || window.innerHeight;
      if (!trigger.isConnected || !rect.width || rect.bottom <= y || rect.top >= y+h) {
        close();
        return;
      }
      const width = Math.min(Math.max(rect.width, 170), w-gutter*2);
      popup.style.width = width + "px";
      const above = Math.max(0, rect.top-y-gap-gutter);
      const below = Math.max(0, y+h-rect.bottom-gap-gutter);
      const full = Math.min(300, choices.offsetHeight + (empty.hidden ? 0 : empty.offsetHeight) + 14);
      const upward = above > below && below < full;
      const height = Math.min(full, upward ? above : below);
      popup.style.maxHeight = height + "px";
      popup.style.left = Math.max(x+gutter, Math.min(rect.left, x+w-width-gutter)) + "px";
      popup.style.top = (upward ? rect.top-gap-popup.offsetHeight : rect.bottom+gap) + "px";
    }
    function onOutside(event) {
      if (!wrapper.contains(event.target) && !popup.contains(event.target)) close();
    }
    function listeners(method) {
      window[method]("resize", position);
      document[method]("scroll", position, true);
      document[method]("pointerdown", onOutside, true);
      document[method]("focusin", onOutside);
      window.visualViewport?.[method]("resize", position);
      window.visualViewport?.[method]("scroll", position);
    }
    function show(search) {
      if (blocked(field)) return;
      if (open) {
        const nextQuery = search ?? query;
        // refresh() also updates query while an IME composition is in progress.
        const unchangedSearch = editable && nextQuery === lastSearch;
        lastSearch = query = nextQuery;
        render(unchangedSearch);
        return;
      }
      closePopup?.();
      closePopup = close;
      open = true;
      lastSearch = query = search ?? "";
      active = -1;
      filtered = [];
      const parent = trigger.closest("dialog[open]") || document.body;
      parent.append(popup); // Внутри активного диалога, иначе фон недоступен для pointer/фокуса.
      popup.hidden = false;
      try { popup.showPopover?.(); } catch { popup.removeAttribute("popover"); }
      trigger.setAttribute("aria-expanded", "true");
      render();
      if (open) listeners("addEventListener");
    }
    function close() {
      if (!open) return;
      open = false;
      listeners("removeEventListener");
      sourceObserver?.disconnect();
      observed = parent = undefined;
      try { popup.hidePopover?.(); } catch { /* fixed layer fallback */ }
      popup.hidden = true;
      wrapper.append(popup);
      trigger.setAttribute("aria-expanded", "false");
      trigger.removeAttribute("aria-activedescendant");
      if (closePopup === close) closePopup = null;
    }
    function refresh() {
      if (!editable) {
        syncStandIn();
        trigger.setAttribute("aria-required", String(field.required));
        display.textContent = field.selectedOptions[0]?.label || field.dataset.placeholder || "Выбрать";
        trigger.title = display.textContent;
      }
      choices.setAttribute("aria-label", nameOf(field, "Варианты"));
      if (open) {
        if (blocked(field)) close();
        else {
          if (editable) query = field.value;
          // Passive refresh must not activate a replacement after a source invalidation.
          render(editable);
        }
      }
    }
    function pick(index) {
      const item = filtered[index];
      if (!open || !item || item.disabled || blocked(field)) return;
      // Enter/click can arrive in the same turn as a mutation, before the observer runs.
      if (editable && !options().some(live => !live.disabled && sameSuggestion(live,item))) {
        render(true);
        return;
      }
      const changed = !selected(item);
      if (editable) field.value = item.value;
      else field.selectedIndex = item.index;
      close();
      trigger.focus({ preventScroll:true });
      refresh();
      if (changed) {
        notifying = true;
        try { dispatch(field); } finally { notifying = false; }
      }
    }
    function move(delta) {
      let next = active;
      if (next < 0) next = delta > 0 ? -1 : filtered.length;
      for (let index = next+delta; index >= 0 && index < filtered.length; index += delta) {
        if (!filtered[index].disabled) { setActive(index); break; }
      }
    }
    trigger.addEventListener("click", event => {
      if (blocked(field)) return;
      if (editable) {
        if (!open) show(field.value);
      } else {
        event.preventDefault();
        trigger.focus({ preventScroll:true });
        if (open) close();
        else show();
      }
    });
    trigger.addEventListener("keydown", event => {
      if (blocked(field) || event.isComposing || event.ctrlKey || event.metaKey) return;
      const key = event.key;
      if (key === "Escape" && open) {
        event.preventDefault();
        event.stopPropagation();
        close();
      } else if (key === "Tab") close();
      else if (key === "ArrowDown" || key === "ArrowUp" || (!editable && (key === "Home" || key === "End"))) {
        event.preventDefault();
        if (!open) {
          show(editable ? field.value : "");
          if (key === "ArrowUp") setActive(last());
          else if (key === "ArrowDown" && active < 0) setActive(first());
        } else if (key === "ArrowDown" || key === "ArrowUp") move(key === "ArrowDown" ? 1 : -1);
        if (key === "Home" || key === "End") setActive(key === "Home" ? first() : last());
      } else if (editable && open && active >= 0 && !event.shiftKey && (key === "Home" || key === "End")) {
        event.preventDefault();
        setActive(key === "Home" ? first() : last());
      } else if (key === "Enter" || (!editable && key === " ")) {
        if (open && active >= 0) { event.preventDefault(); pick(active); }
        else if (!editable) {
          event.preventDefault();
          if (open) close();
          else show();
        } else if (open) close();
      } else if (!editable && !event.altKey && key.length === 1) {
        event.preventDefault();
        show();
        const now = performance.now();
        const letter = normalize(key);
        const repeated = now-lastType < 650 && typed === letter;
        typed = now-lastType < 650 && !repeated ? typed+letter : letter;
        lastType = now;
        const matched = filtered.map((item,index) => !item.disabled && normalize(item.label).startsWith(typed) ? index : -1)
          .filter(index => index >= 0);
        if (matched.length) setActive(repeated ? matched.find(index => index > active) ?? matched[0] : matched[0]);
      }
    });
    choices.addEventListener("mousedown", event => event.preventDefault());
    choices.addEventListener("click", event => {
      const row = event.target.closest("[data-index]");
      if (row && choices.contains(row)) pick(Number(row.dataset.index));
    });
    if (editable) {
      const search = event => { if (!notifying && !event.isComposing) show(field.value); };
      field.addEventListener("input", search);
      field.addEventListener("compositionend", search);
    }
    observe(field, refresh, ["disabled","readonly","required","aria-label","aria-labelledby","aria-describedby",
      "aria-invalid","selected","label","value","hidden"]);
    refresh();
  }

  const ONE_DAY = 86400000;
  const dateOf = (year,month,date) => {
    const value = new Date(0);
    value.setUTCFullYear(year,month,date);
    return value;
  };
  const MIN = dateOf(1,0,1), MAX = dateOf(9999,11,31);
  const epoch = dateOf(1970,0,1);
  const y = date => date.getUTCFullYear();
  const m = date => date.getUTCMonth();
  const d = date => date.getUTCDate();
  const add = (date,count) => new Date(+date + count * ONE_DAY);
  const monday = date => (date.getUTCDay()+6)%7;
  function parse(value) {
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(value || "");
    if (!match) return null;
    const [,year,month,day] = match.map(Number);
    const date = dateOf(year, month-1, day);
    return year >= 1 && y(date) === year && m(date) === month-1 && d(date) === day ? date : null;
  }
  const iso = date => [String(y(date)).padStart(4,"0"), String(m(date)+1).padStart(2,"0"),
    String(d(date)).padStart(2,"0")].join("-");
  const formMonth = new Intl.DateTimeFormat("ru", { month:"long", year:"numeric", timeZone:"UTC" });
  const formFull = new Intl.DateTimeFormat("ru", { dateStyle:"full", timeZone:"UTC" });
  const formWeekday = new Intl.DateTimeFormat("ru", { weekday:"long", timeZone:"UTC" });
  const formDate = new Intl.DateTimeFormat("ru", { day:"numeric", month:"short", year:"numeric", timeZone:"UTC" });
  const toTitle = text => text.replace(/^./u, letter => letter.toLocaleUpperCase("ru"));
  const TODAY = (() => { const local = new Date(); return dateOf(local.getFullYear(),local.getMonth(),local.getDate()); })();
  const monthShift = (date, n) => {
    const days = d(dateOf(y(date),m(date)+n+1,0));
    return dateOf(y(date),m(date)+n,Math.min(d(date),days));
  };
  function smallAction(kind, title, shift) {
    const button = element("button", "mp-small");
    button.type = "button";
    button.setAttribute("aria-label", title);
    if (shift) button.dataset.shift = shift;
    button.append(icon(kind));
    return button;
  }

  function calendar(field) {
    const panel = element("dialog", "mp-calendar");
    if (typeof panel.showModal !== "function") return;
    panel.id = id();
    const wrapper = element("span", "mp-control mp-date");
    const trigger = element("span", "mp-trigger");
    trigger.setAttribute("role", "button");
    trigger.setAttribute("aria-haspopup", "dialog");
    trigger.setAttribute("aria-controls", panel.id);
    trigger.setAttribute("aria-expanded", "false");
    const display = element("span", "mp-value");
    trigger.append(display,icon("calendar"));
    wrapper.append(trigger);
    const syncStandIn = standIn(field, wrapper, trigger, "Дата");
    const banner = element("div", "mp-calendar-top");
    const title = element("h2", "", "Выбрать дату");
    title.id = id();
    panel.setAttribute("aria-labelledby", title.id);
    const dismiss = smallAction("close","Закрыть календарь");
    banner.append(title, dismiss);
    const header = element("div", "mp-calendar-nav");
    const previous = smallAction("left","Предыдущий месяц",-1);
    const next = smallAction("right","Следующий месяц",1);
    const month = element("span", "mp-month");
    month.id = id();
    month.setAttribute("aria-live", "polite");
    header.append(previous,month,next);
    const table = element("table", "mp-grid");
    table.setAttribute("role","grid");
    table.setAttribute("aria-labelledby", month.id);
    const headings = element("thead");
    const tr = element("tr");
    ["Пн","Вт","Ср","Чт","Пт","Сб","Вс"].forEach((name,i) => {
      const th = element("th", "", name);
      th.scope = "col";
      th.abbr = ["Понедельник","Вторник","Среда","Четверг","Пятница","Суббота","Воскресенье"][i];
      tr.append(th);
    });
    headings.append(tr);
    const grid = element("tbody");
    table.append(headings,grid);
    const footer = element("div","mp-calendar-foot");
    const today = element("button","mp-text-action","Сегодня");
    const clear = element("button","mp-text-action","Очистить");
    today.type = clear.type = "button";
    footer.append(clear,today);
    const box = element("div","mp-calendar-body");
    box.append(banner,header,table,footer);
    panel.append(box);
    document.body.append(panel);
    let cursor = TODAY;
    const min = () => parse(field.min) || MIN;
    const max = () => parse(field.max) || MAX;
    const clamp = value => value < min() ? min() : value > max() ? max() : value;
    function allowed(date) {
      if (date < min() || date > max()) return false;
      if (field.step === "any") return true;
      const step = +field.step;
      if (!(step > 0) || !Number.isFinite(step) || step === 1) return true;
      const base = parse(field.min) || parse(field.getAttribute("value")) || epoch;
      const times = (+date - +base)/ONE_DAY/step;
      return Math.abs(times-Math.round(times)) < 1e-8;
    }
    function refresh() {
      const chosen = parse(field.value);
      display.textContent = chosen ? formDate.format(chosen) : "Выбрать дату";
      trigger.title = chosen ? toTitle(formFull.format(chosen)) : "Выбрать дату";
      syncStandIn(": " + display.textContent + (chosen ? ", " + formWeekday.format(chosen) : ""));
      if (panel.open) {
        if (blocked(field)) panel.close();
        else {
          cursor = clamp(cursor);
          render(grid.contains(document.activeElement));
        }
      }
    }
    function render(moveFocus) {
      const ref = dateOf(y(cursor),m(cursor),1);
      const focus = iso(cursor);
      const start = add(ref,-monday(ref));
      const title = toTitle(formMonth.format(cursor));
      if (month.textContent !== title) month.textContent = title;
      previous.setAttribute("aria-disabled", String(ref<=min()));
      next.setAttribute("aria-disabled", String(dateOf(y(cursor),m(cursor)+1,1)>max()));
      today.disabled = !allowed(TODAY);
      clear.disabled = field.required || !field.value;
      const rows = [];
      let active = null;
      for (let row = 0; row < 6; row++) {
        const week = element("tr");
        for (let col = 0; col < 7; col++) {
          const day = add(start,row*7+col);
          const value = iso(day);
          const cell = element("td");
          const button = element("button", "mp-day", String(d(day)));
          button.type = "button";
          button.tabIndex = value === focus ? 0 : -1;
          button.dataset.date = value;
          button.setAttribute("aria-label", formFull.format(day));
          if (!allowed(day)) button.setAttribute("aria-disabled", "true");
          if (m(day) !== m(cursor)) button.dataset.outside = "";
          if (+day === +TODAY) button.setAttribute("aria-current", "date");
          cell.setAttribute("aria-selected", String(value === field.value));
          cell.append(button);
          week.append(cell);
          if (value === focus) active = button;
        }
        rows.push(week);
      }
      grid.replaceChildren(...rows);
      if (moveFocus) active?.focus({ preventScroll:true });
    }
    function show() {
      if (panel.open || blocked(field)) return;
      closePopup?.();
      cursor = clamp(parse(field.value) || TODAY);
      render(false);
      panel.showModal();
      trigger.setAttribute("aria-expanded", "true");
      grid.querySelector("[tabindex='0']")?.focus({ preventScroll:true });
    }
    function pick(date) {
      if (blocked(field) || (date && !allowed(date)) || (!date && field.required)) return;
      const value = date ? iso(date) : "";
      const changed = field.value !== value;
      field.value = value;
      panel.close();
      refresh();
      if (changed) dispatch(field);
    }
    trigger.addEventListener("click", event => {
      event.preventDefault();
      show();
    });
    trigger.addEventListener("keydown", event => {
      if (["Enter"," ","ArrowDown","ArrowUp"].includes(event.key)) { event.preventDefault(); show(); }
    });
    for (const button of [previous,next]) button.addEventListener("click", () => {
      if (button.getAttribute("aria-disabled") === "true") return;
      cursor = clamp(monthShift(cursor, Number(button.dataset.shift)));
      render(false);
    });
    panel.addEventListener("close", () => {
      trigger.setAttribute("aria-expanded", "false");
      trigger.focus({ preventScroll:true });
    });
    grid.addEventListener("click", event => {
      const node = event.target.closest("[data-date]:not([aria-disabled=true])");
      if (node) {
        const date = parse(node.dataset.date);
        if (date) pick(date);
      }
    });
    grid.addEventListener("keydown", event => {
      const node = event.target.closest("[data-date]");
      const start = parse(node?.dataset.date);
      if (!start || event.ctrlKey || event.metaKey || event.altKey) return;
      const arrows = { ArrowLeft:-1, ArrowRight:1, ArrowUp:-7, ArrowDown:7 };
      let date;
      if (Object.hasOwn(arrows,event.key)) date = add(start,arrows[event.key]);
      else if (event.key === "Home") date = add(start,-monday(start));
      else if (event.key === "End") date = add(start,6-monday(start));
      else if (event.key === "PageUp" || event.key === "PageDown") {
        date = monthShift(start,(event.key === "PageUp" ? -1 : 1)*(event.shiftKey ? 12 : 1));
      } else return;
      event.preventDefault();
      cursor = clamp(date);
      render(true);
    });
    dismiss.addEventListener("click", () => panel.close());
    clear.addEventListener("click", () => pick(null));
    today.addEventListener("click", () => pick(TODAY));
    observe(field, refresh, ["disabled","readonly","required","aria-label","aria-labelledby","aria-describedby",
      "aria-invalid","min","max","step","value"]);
    refresh();
  }

  function enhance(root = document) {
    const nodes = [...root.querySelectorAll(selector)];
    if (root.matches?.(selector)) nodes.unshift(root);
    for (const field of nodes) {
      if (registry.has(field)) continue;
      if (field.tagName === "SELECT") {
        if (!field.multiple && field.size <= 1) connectList(field,false);
      } else if (field.type === "date") calendar(field);
      else if (field.list && !["number","range","color","datetime-local","month","time","week"].includes(field.type)) {
        connectList(field,true,field.list);
      }
    }
  }
  window.MiGOPickers = Object.freeze({ enhance, refresh:field => registry.get(field)?.() });
})();
