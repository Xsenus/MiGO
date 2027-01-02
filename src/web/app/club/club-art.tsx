import s from "./club.module.css";

// Фирменные векторные элементы из docs/product-preview/player.html.
export function Wordmark() {
  return (
    <span className={s.logo} translate="no">
      <svg aria-hidden="true" viewBox="0 0 36 32" width="36" height="32">
        <path d="M9 2H36L27 30H0Z" fill="var(--accent)"/>
        <path d="M7 8H34M2 24H29M18 8L13 24M4 16H32" fill="none" stroke="currentColor" strokeWidth="1.5"/>
        <circle cx="24" cy="12" r="2.4" fill="currentColor"/>
      </svg>
      MiGO
    </span>
  );
}

export function Poster({ staff = false, multiVenue = false, lessons = false }: { staff?: boolean; multiVenue?: boolean; lessons?: boolean }) {
  return (
    <div className={s.poster}>
      <div>
        <span>{lessons ? "Пиклбол · Выбор занятия" : multiVenue ? "Пиклбол · Квитанции" : staff ? "Пиклбол · Новосибирск" : <>Пиклбол&nbsp; / &nbsp;60 минут</>}</span>
        <h1>{staff ? <>Кабинет<br/>клуба</> : <>Запись<br/>на корт</>}</h1>
      </div>
      <svg className={s.ball} viewBox="0 0 400 300" fill="none" aria-hidden="true" focusable="false">
        <defs>
          <linearGradient id="sideline" x1="0" y1="0" x2=".85" y2=".65">
            <stop offset=".22" stopColor="white" stopOpacity="0"/>
            <stop offset=".66" stopColor="white"/>
          </linearGradient>
          <mask id="fade"><rect width="400" height="300" fill="url(#sideline)"/></mask>
          <radialGradient id="rubber" cx=".28" cy=".23" r=".82">
            <stop stopColor="var(--ball-light)"/>
            <stop offset=".43" stopColor="var(--accent)"/>
            <stop offset=".78" stopColor="var(--ball-shadow)"/>
            <stop offset=".96" stopColor="var(--ball-floor)"/>
            <stop offset="1" stopColor="var(--ball-shadow)"/>
          </radialGradient>
          <radialGradient id="ground">
            <stop stopColor="var(--shadow)" stopOpacity=".7"/>
            <stop offset="1" stopColor="var(--shadow)" stopOpacity="0"/>
          </radialGradient>
          <linearGradient id="cut" x2=".3" y2="1">
            <stop stopColor="var(--hole-rim)"/>
            <stop offset=".3" stopColor="var(--hole)"/>
            <stop offset="1" stopColor="var(--ball-floor)"/>
          </linearGradient>
          <g id="perforation">
            <circle r="11" cy=".8" fill="var(--ball-light)" opacity=".72"/>
            <circle r="10.5" fill="url(#cut)"/>
          </g>
        </defs>
        <g mask="url(#fade)"><g transform="rotate(-28 200 150)">
          <path d="M-145 123H560V420H-145Z" fill="var(--accent)" opacity=".09"/>
          <path d="M-170 126H560M-75 224H177M176-50V430M337-60V485" stroke="var(--strong-ink)" strokeWidth="3.5" opacity=".62"/>
          <path d="M-170 234H166V370H-170Z" fill="var(--accent)" opacity=".1"/>
        </g></g>
        <ellipse cx="286" cy="221" rx="135" ry="46" transform="rotate(-12 286 221)" fill="url(#ground)"/>
        <g transform="translate(270 142) rotate(-18)">
          <circle r="103" fill="url(#rubber)"/>
          <use href="#perforation" transform="translate(-60 -72) rotate(-40) scale(.9 .39)"/>
          <use href="#perforation" transform="translate(-19 -88) rotate(-10) scale(.91 .5)"/>
          <use href="#perforation" transform="translate(28 -83) rotate(21) scale(.96 .58)"/>
          <use href="#perforation" transform="translate(68 -58) rotate(47) scale(.94 .52)"/>
          <use href="#perforation" transform="translate(-86 -31) rotate(-69) scale(.93 .45)"/>
          <use href="#perforation" transform="translate(-41 -38) rotate(-43) scale(1 .84)"/>
          <use href="#perforation" transform="translate(9 -43) scale(1 .91)"/>
          <use href="#perforation" transform="translate(52 -20) rotate(67) scale(1 .86)"/>
          <use href="#perforation" transform="translate(91 -14) rotate(77) scale(.9 .42)"/>
          <use href="#perforation" transform="translate(-92 15) rotate(82) scale(.95 .41)"/>
          <use href="#perforation" transform="translate(-54 10) rotate(77) scale(1 .85)"/>
          <use href="#perforation" transform="translate(-5 3) scale(1.03)"/>
          <use href="#perforation" transform="translate(38 28) rotate(-54) scale(1 .88)"/>
          <use href="#perforation" transform="translate(84 32) rotate(-63) scale(.95 .49)"/>
          <use href="#perforation" transform="translate(-66 56) rotate(50) scale(.98 .55)"/>
          <use href="#perforation" transform="translate(-24 51) rotate(31) scale(1 .83)"/>
          <use href="#perforation" transform="translate(19 73) rotate(-15) scale(.98 .7)"/>
          <use href="#perforation" transform="translate(56 75) rotate(-41) scale(.92 .4)"/>
          <use href="#perforation" transform="translate(-26 91) rotate(18) scale(.93 .37)"/>
        </g>
      </svg>
    </div>
  );
}
