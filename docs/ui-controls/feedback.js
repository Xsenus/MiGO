/* Автономные состояния интерфейса. Никаких HTML-вставок, API или сведений об операции. */
(() => {
  "use strict";
  const labels = Object.freeze({
    success: "Успех", info: "Информация", warning: "Предупреждение", error: "Ошибка",
  });
  const paths = Object.freeze({
    success: "M8 12l2.5 2.5L16 9",
    info: "M12 11v5m0-8h.01",
    warning: "M12 8v5m0 3h.01",
    error: "m9 9 6 6m0-6-6 6",
    close: "m6 6 12 12M6 18 18 6",
  });
  let serial = 0;
  const idFor = prefix => {
    let id;
    do { id = "ui-feedback-" + prefix + "-" + ++serial; }
    while (document.getElementById(id));
    return id;
  };
  const validKind = kind => Object.hasOwn(labels,kind) ? kind : "info";
  const asText = value => typeof value === "string" ? value.trim() : "";
  const make = (tag,cls,copy = "") => {
    const node = document.createElement(tag);
    node.className = cls;
    node.textContent = copy;
    return node;
  };
  const button = (label,cls) => {
    const node = make("button",cls,label);
    node.type = "button";
    return node;
  };

  function icon(name) {
    const ns = "http://www.w3.org/2000/svg";
    const svg = document.createElementNS(ns,"svg");
    svg.classList.add("ui-feedback-icon");
    svg.setAttribute("viewBox","0 0 24 24");
    svg.setAttribute("aria-hidden","true");
    svg.setAttribute("focusable","false");
    const frame = document.createElementNS(ns,"path");
    if (name === "warning") frame.setAttribute("d","M10.7 4.4a1.5 1.5 0 0 1 2.6 0l7.4 12.8a1.5 1.5 0 0 1-1.3 2.3H4.6a1.5 1.5 0 0 1-1.3-2.3z");
    else frame.setAttribute("d","M21 12a9 9 0 1 1-18 0 9 9 0 0 1 18 0Z");
    const line = document.createElementNS(ns,"path");
    line.setAttribute("d",paths[name]);
    if (name !== "close") svg.append(frame);
    svg.append(line);
    return svg;
  }

  function notice({kind,title,detail} = {}) {
    kind = validKind(kind);
    const node = make("div","ui-notice");
    node.dataset.kind = kind;
    const symbol = make("span","ui-feedback-symbol");
    symbol.append(icon(kind));
    const body = make("div","ui-feedback-copy");
    const heading = make("strong","ui-feedback-title",asText(title) || labels[kind]);
    body.append(heading);
    if (asText(detail)) body.append(make("p","ui-feedback-detail",asText(detail)));
    node.append(symbol,body);
    return node;
  }

  // Валидация принадлежит вызывающему коду. Существующие ссылки на подсказки сохраняются.
  function field(input, {messageNode,message = "",kind = "error"} = {}) {
    if (!input || !messageNode) return;
    const copy = asText(message);
    const tone = validKind(kind);
    messageNode.id ||= idFor("field");
    messageNode.classList.add("ui-field-note");
    messageNode.dataset.kind = tone;
    messageNode.hidden = !copy;
    messageNode.replaceChildren();
    if (copy) messageNode.append(icon(tone),make("span","",copy));
    const described = new Set((input.getAttribute("aria-describedby") || "").split(/\s+/).filter(Boolean));
    if (copy) described.add(messageNode.id);
    else described.delete(messageNode.id);
    if (described.size) input.setAttribute("aria-describedby",[...described].join(" "));
    else input.removeAttribute("aria-describedby");
    if (copy && tone === "error") {
      input.setAttribute("aria-invalid","true");
      input.setAttribute("data-ui-invalid","");
    } else {
      input.removeAttribute("aria-invalid");
      input.removeAttribute("data-ui-invalid");
    }
  }

  let confirmDialog = null;
  function confirm({title,detail,actionLabel,cancelLabel = "Отмена",kind = "info",trigger} = {}) {
    const target = trigger instanceof HTMLElement ? trigger : document.activeElement;
    const heading = asText(title);
    const command = asText(actionLabel);
    if (!heading || !command || confirmDialog) return Promise.resolve(false);
    const tone = validKind(kind);
    const dialog = make("dialog","ui-confirm");
    if (typeof dialog.showModal !== "function") return Promise.resolve(false);
    const sheet = notice({kind:tone,title:heading,detail});
    const question = sheet.querySelector(".ui-feedback-title");
    const body = sheet.querySelector(".ui-feedback-detail");
    question.id = idFor("title");
    dialog.setAttribute("aria-labelledby",question.id);
    if (body) {
      body.id = idFor("description");
      dialog.setAttribute("aria-describedby",body.id);
    }
    dialog.dataset.kind = tone;
    if (tone === "warning" || tone === "error") dialog.setAttribute("role","alertdialog");
    const controls = make("div","ui-confirm-actions");
    const cancel = button(asText(cancelLabel) || "Отмена","ui-feedback-button");
    const accept = button(command,"ui-feedback-button ui-confirm-action");
    cancel.autofocus = true;
    controls.append(cancel,accept);
    dialog.append(sheet,controls);
    document.body.append(dialog);
    confirmDialog = dialog;
    return new Promise(resolve => {
      cancel.addEventListener("click", () => dialog.close());
      accept.addEventListener("click", () => dialog.close("confirmed"));
      dialog.addEventListener("keydown", event => {
        if (event.key !== "Tab") return;
        if ((event.shiftKey && document.activeElement === cancel) ||
            (!event.shiftKey && document.activeElement === accept)) {
          event.preventDefault();
          (event.shiftKey ? accept : cancel).focus();
        }
      });
      dialog.addEventListener("close", () => {
        const accepted = dialog.returnValue === "confirmed";
        dialog.remove();
        confirmDialog = null;
        if (target instanceof HTMLElement && target.isConnected) target.focus({preventScroll:true});
        resolve(accepted);
      }, {once:true});
      try {
        dialog.showModal();
        cancel.focus();
      } catch {
        dialog.remove();
        confirmDialog = null;
        resolve(false);
      }
    });
  }

  let region, speaker, current, speech = 0;
  const waiting = [];
  const modalSelector = CSS.supports("selector(dialog:modal)") ? "dialog:modal" : "dialog[open]";
  const blockingSurfaces = modalSelector + ",.mp-popup:not([hidden])";
  const now = () => performance.now();

  function prepare() {
    if (region) return;
    region = make("div","ui-toast-region");
    region.setAttribute("role","region");
    region.setAttribute("aria-label","Уведомления");
    region.hidden = true;
    speaker = make("div","ui-feedback-sr");
    speaker.setAttribute("role","status");
    speaker.setAttribute("aria-atomic","true");
    document.body.append(region,speaker);
    const manager = new MutationObserver(records => {
      if (records.some(({attributeName,target}) =>
        attributeName === "open" && target instanceof HTMLDialogElement ||
        attributeName === "hidden" && target.matches(".mp-popup"))) checkSurface();
    });
    manager.observe(document.body,{subtree:true,attributes:true,attributeFilter:["open","hidden"]});
    document.addEventListener("visibilitychange",checkSurface);
  }

  function speak(item) {
    clearTimeout(speech);
    speaker.textContent = "";
    speech = setTimeout(() => {
      if (item !== current || region.hidden) return;
      speaker.textContent = [labels[item.kind],item.title,item.detail].filter(Boolean).join(". ");
      item.spoken = true;
    },45);
  }

  function pause(item) {
    if (!item.timer) return;
    clearTimeout(item.timer);
    item.timer = 0;
    item.remaining = Math.max(0,item.remaining - (now() - item.started));
  }

  function resume(item) {
    if (!item.timed || item.timer || item.hover || item.focused ||
        region.hidden || document.hidden) return;
    item.started = now();
    item.timer = setTimeout(() => dismiss(item),item.remaining);
  }

  function dismiss(item, restoreActionFocus = false) {
    if (item !== current) {
      const index = waiting.indexOf(item);
      if (index >= 0) waiting.splice(index,1);
      return;
    }
    pause(item);
    const shouldRestore = item.node.contains(document.activeElement) ||
      (restoreActionFocus && document.activeElement === document.body);
    clearTimeout(speech);
    speaker.textContent = "";
    item.node.remove();
    current = null;
    checkSurface();
    if (shouldRestore) {
      const target = item.returnTo;
      if (target instanceof HTMLElement && target.isConnected && !region.contains(target))
        target.focus({preventScroll:true});
      else if (current) current.close.focus();
    }
  }

  function present(item) {
    current = item;
    const node = notice(item);
    node.classList.add("ui-toast");
    const remove = button("","ui-toast-close");
    remove.setAttribute("aria-label","Закрыть уведомление");
    remove.append(icon("close"));
    remove.addEventListener("click", () => dismiss(item));
    item.node = node;
    item.close = remove;
    if (item.action) {
      const run = button(item.action.label,"ui-feedback-button ui-toast-action");
      node.querySelector(".ui-feedback-copy").append(run);
      run.addEventListener("click",async () => {
        const startedFocused = document.activeElement === run;
        run.disabled = true;
        try {
          await item.action.run();
          dismiss(item,startedFocused);
        } catch {
          if (item !== current) return;
          item.kind = "error";
          item.detail = item.action.error || "Не удалось выполнить действие. Попробуйте ещё раз.";
          node.dataset.kind = item.kind;
          node.querySelector(".ui-feedback-symbol").replaceChildren(icon(item.kind));
          let detail = node.querySelector(".ui-feedback-detail");
          if (!detail) {
            detail = make("p","ui-feedback-detail");
            run.before(detail);
          }
          detail.textContent = item.detail;
          run.disabled = false;
          if (startedFocused && document.activeElement === document.body) run.focus();
          item.spoken = false;
          speak(item);
        }
      });
    }
    node.append(remove);
    node.addEventListener("pointerenter", event => {
      if (event.pointerType === "touch") return;
      item.hover = true;
      pause(item);
    });
    node.addEventListener("pointerleave", () => {
      item.hover = false;
      resume(item);
    });
    node.addEventListener("focusin", event => {
      if (event.relatedTarget && !region.contains(event.relatedTarget)) item.returnTo = event.relatedTarget;
      item.focused = true;
      pause(item);
    });
    node.addEventListener("focusout", event => {
      if (node.contains(event.relatedTarget)) return;
      item.focused = false;
      resume(item);
    });
    region.replaceChildren(node);
    speak(item);
    resume(item);
  }

  function checkSurface() {
    const wasHidden = region.hidden;
    const blocked = document.hidden || Boolean(document.querySelector(blockingSurfaces));
    region.hidden = blocked || (!current && !waiting.length);
    if (current) {
      if (blocked) pause(current);
      else {
        if (wasHidden) {
          current.hover = matchMedia("(any-hover: hover)").matches && current.node.matches(":hover");
          current.focused = current.node.contains(document.activeElement);
          if (!current.spoken) speak(current);
        }
        resume(current);
      }
    } else if (!blocked && waiting.length) {
      present(waiting.shift());
    }
  }

  // Один слой и одна озвучка. Критичные состояния остаются на странице, пока их не исправят.
  function toast({kind,title,detail,persistent = false,duration = 6000,action} = {}) {
    prepare();
    kind = validKind(kind);
    title = asText(title) || labels[kind];
    detail = asText(detail);
    const usable = asText(action?.label) && typeof action?.run === "function";
    action = usable ? {label:asText(action.label),run:action.run,error:asText(action.error)} : null;
    const timed = !persistent && !action && (kind === "info" || kind === "success");
    const remaining = Number.isFinite(duration) ? Math.max(5000,Math.min(duration,60000)) : 6000;
    let item = !action && [current,...waiting].find(note =>
      !note?.action && note?.kind === kind && note.title === title &&
      note.detail === detail && note.timed === timed);
    if (!item) {
      item = {kind,title,detail,action,timed,remaining,returnTo:document.activeElement};
      waiting.push(item);
      checkSurface();
    }
    return () => dismiss(item);
  }

  window.MiGOFeedback = Object.freeze({notice,field,confirm,toast});
})();
