// Toplu lead acma (KREDI HARCAR). Once sunucudan hesap alinir (kredi harcamaz), onay penceresinde kac kredi
// gidecegi gosterilir; yalnizca onaylanirsa is baslar. Firmalar sayfasi ve firma detayi birlikte kullanir.
(function () {
    function ask(o) {
        o.button.disabled = true;
        var url = o.quoteUrl + '?' + o.ids.map(function (id) { return 'ids=' + id; }).join('&');
        return fetch(url, { headers: { Accept: 'application/json' }, cache: 'no-store' })
            .then(function (r) {
                return r.json().catch(function () { return {}; }).then(function (d) {
                    if (!r.ok) throw new Error(d.error || '');
                    return d;
                });
            })
            .then(function (d) {
                if (typeof d.credits !== 'number') throw new Error('');
                if (d.credits === 0) { window.egToast.info(d.message); return; }
                return window.egDialog.confirm({ tone: 'credit', title: d.title, message: d.message, okText: d.ok }).then(function (ok) {
                    if (!ok) return;
                    var body = new FormData();
                    o.ids.forEach(function (id) { body.append('ids', id); });
                    body.append('confirmedCredits', d.credits);
                    body.append('returnUrl', window.location.pathname + window.location.search);
                    var token = document.querySelector('input[name="__RequestVerificationToken"]');
                    if (token) body.append('__RequestVerificationToken', token.value);
                    if (o.onStart) o.onStart();
                    window.EgebisProgress.start({
                        url: o.revealUrl,
                        body: body,
                        title: 'Kişiler açılıyor',
                        hint: 'İptal ederseniz kalan kişiler için kredi harcanmaz.'
                    });
                });
            })
            .catch(function (e) { window.egToast.error(e.message || 'Kredi hesabı alınamadı. Kredi harcanmadı, yeniden deneyin.'); })
            .then(function () { o.button.disabled = false; });
    }

    window.EgebisReveal = { ask: ask };

    var all = document.getElementById('revealAllButton');
    if (all) all.addEventListener('click', function () {
        ask({ ids: [Number(all.getAttribute('data-company-id'))], quoteUrl: all.getAttribute('data-quote-url'), revealUrl: all.getAttribute('data-reveal-url'), button: all });
    });
})();
