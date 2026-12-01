window.addEventListener('scroll', () => {
    const navbar = document.querySelector('.navbar');
    if (window.scrollY > 50) {
        navbar.style.padding = '10px 0';
        navbar.style.background = 'rgba(9, 9, 11, 0.9)';
    } else {
        navbar.style.padding = '15px 0';
        navbar.style.background = 'rgba(24, 24, 27, 0.7)';
    }
});

// E1/E3: читаем ТОТ ЖЕ update_info.json, что и лаунчер при проверке обновлений
// (raw.githubusercontent.com отдаёт CORS *). Из него берём:
//  - Version    — честный номер версии в бейдже вместо выдуманного «V1.0.0 STABLE»;
//  - DownloadUrl — прямую ссылку на свежий установщик (fallback — страница релизов).
// Если манифест недоступен — кнопка уже ведёт на страницу релизов, ничего не ломается.
(async () => {
    const MANIFEST_URL =
        'https://raw.githubusercontent.com/JohnAG013/KvantLauncher/main/update_info.json';
    const RELEASES_URL = 'https://github.com/JohnAG013/KvantLauncher/releases';

    try {
        const resp = await fetch(MANIFEST_URL, { cache: 'no-store' });
        if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
        const data = await resp.json();

        const badge = document.getElementById('version-badge');
        if (badge && data.Version) {
            badge.textContent = `Версия ${data.Version}`;
        }

        const btn = document.getElementById('download-btn');
        if (btn && typeof data.DownloadUrl === 'string' && data.DownloadUrl.startsWith('https://')) {
            btn.href = data.DownloadUrl;
        }
    } catch (e) {
        // Тихий фоллбэк: бейдж и кнопка остаются с честными значениями по умолчанию.
        console.info('update_info.json недоступен, используется страница релизов:', e);
    }
})();

// Плавная анимация появления карточек при скролле
const observerOptions = {
    threshold: 0.1
};

const observer = new IntersectionObserver((entries) => {
    entries.forEach(entry => {
        if (entry.isIntersecting) {
            entry.target.style.opacity = '1';
            entry.target.style.transform = 'translateY(0)';
        }
    });
}, observerOptions);

document.querySelectorAll('.feature-card').forEach(card => {
    card.style.opacity = '0';
    card.style.transform = 'translateY(30px)';
    card.style.transition = 'all 0.6s ease-out';
    observer.observe(card);
});
