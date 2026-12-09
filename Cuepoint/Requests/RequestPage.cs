using System.Net;

namespace Cuepoint.Requests;

/// <summary>
/// The page guests ask for songs on: a search of the library, each song found with an Ask button, a name to give
/// with requests (remembered on the phone), and their requests with how each is getting on. Made for a phone, dark,
/// as a club is, and all in one page, as it's served by <see cref="RequestServer"/> with nothing else.
/// </summary>
static class RequestPage
{
    public static string Html(string title) => Template.Replace("{{TITLE}}", WebUtility.HtmlEncode(title));

    const string Template = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
        <meta charset="utf-8">
        <meta name="viewport" content="width=device-width, initial-scale=1">
        <meta name="color-scheme" content="dark">
        <title>{{TITLE}}</title>
        <style>
          * { box-sizing: border-box; }
          body { margin: 0; font: 17px/1.4 system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; background: #121417; color: #e8eaed; }
          main { max-width: 640px; margin: 0 auto; padding: 20px 16px 40px; }
          h1 { font-size: 24px; margin: 0 0 16px; }
          h2 { font-size: 15px; text-transform: uppercase; letter-spacing: .06em; color: #9aa0a6; margin: 28px 0 8px; }
          input { width: 100%; font: inherit; color: inherit; background: #1e2125; border: 1px solid #3c4043; border-radius: 10px; padding: 12px 14px; }
          input:focus { outline: 2px solid #f29d38; border-color: transparent; }
          label { display: block; font-size: 14px; color: #9aa0a6; margin: 12px 0 4px; }
          ul { list-style: none; margin: 0; padding: 0; }
          li { display: flex; align-items: center; gap: 12px; padding: 10px 0; border-bottom: 1px solid #2a2d31; }
          .song { flex: 1; min-width: 0; }
          .title { font-weight: 600; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
          .artist { color: #9aa0a6; font-size: 15px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
          .length, .state { color: #9aa0a6; font-size: 14px; white-space: nowrap; }
          .state.played { color: #81c995; }
          .state.coming { color: #f29d38; }
          button { font: inherit; font-weight: 600; color: #121417; background: #f29d38; border: 0; border-radius: 8px; padding: 8px 16px; }
          button:disabled { background: #3c4043; color: #9aa0a6; }
          #message { min-height: 1.4em; margin: 12px 0 0; color: #f29d38; }
          .hint { color: #9aa0a6; font-size: 15px; }
        </style>
        </head>
        <body>
        <main>
          <h1>{{TITLE}}</h1>
          <input id="search" type="search" placeholder="Search for an artist or song" autocomplete="off" enterkeyhint="search" aria-label="Search">
          <label for="name">Your name, for the DJ (optional)</label>
          <input id="name" type="text" maxlength="30" autocomplete="nickname" placeholder="Your name">
          <p id="message" role="status"></p>
          <ul id="results"></ul>
          <p id="none" class="hint" hidden>Nothing found. Try fewer words.</p>
          <h2 id="mine-heading" hidden>Your requests</h2>
          <ul id="mine"></ul>
        </main>
        <script>
          const search = document.getElementById("search");
          const name = document.getElementById("name");
          const results = document.getElementById("results");
          const none = document.getElementById("none");
          const message = document.getElementById("message");
          const mine = document.getElementById("mine");
          const mineHeading = document.getElementById("mine-heading");
          name.value = localStorage.getItem("name") || "";
          name.addEventListener("change", () => localStorage.setItem("name", name.value.trim()));

          function item(title, artist, right) {
            const li = document.createElement("li");
            const song = document.createElement("div");
            song.className = "song";
            const t = document.createElement("div");
            t.className = "title";
            t.textContent = title;
            const a = document.createElement("div");
            a.className = "artist";
            a.textContent = artist;
            song.append(t, a);
            li.append(song, right);
            return li;
          }

          let searching = 0;
          async function find() {
            const query = search.value.trim();
            const asked = ++searching;
            if (!query) {
              results.replaceChildren();
              none.hidden = true;
              return;
            }
            try {
              const response = await fetch("/search?q=" + encodeURIComponent(query));
              const songs = await response.json();
              if (asked !== searching) return;
              results.replaceChildren(...songs.map(found => {
                const right = document.createElement("div");
                const length = document.createElement("span");
                length.className = "length";
                length.textContent = found.length;
                const ask = document.createElement("button");
                ask.textContent = "Ask";
                ask.addEventListener("click", () => request(found, ask));
                right.append(length, " ", ask);
                return item(found.title, found.artist, right);
              }));
              none.hidden = songs.length > 0;
            } catch {
              message.textContent = "Can't reach the DJ's computer: are you on the same Wi-Fi?";
            }
          }
          let timer;
          search.addEventListener("input", () => { clearTimeout(timer); timer = setTimeout(find, 250); });

          async function request(found, button) {
            button.disabled = true;
            localStorage.setItem("name", name.value.trim());
            try {
              const response = await fetch("/ask", {
                method: "POST",
                headers: { "Content-Type": "application/x-www-form-urlencoded" },
                body: new URLSearchParams({ id: found.id, name: name.value.trim() }),
              });
              const result = await response.json();
              message.textContent = result.ok ? "Asked for " + found.title + ". Thanks!" : result.message;
              button.textContent = result.ok ? "Asked" : "Ask";
              button.disabled = result.ok;
              refresh();
            } catch {
              button.disabled = false;
              message.textContent = "Can't reach the DJ's computer: are you on the same Wi-Fi?";
            }
          }

          async function refresh() {
            try {
              const response = await fetch("/mine");
              const requests = await response.json();
              mineHeading.hidden = requests.length === 0;
              mine.replaceChildren(...requests.map(request => {
                const state = document.createElement("span");
                state.className = "state" + (request.state === "played" ? " played" : request.state === "coming up" ? " coming" : "");
                state.textContent = request.state;
                return item(request.title, request.artist, state);
              }));
            } catch {
              // Tried again shortly.
            }
          }
          refresh();
          setInterval(refresh, 15000);
        </script>
        </body>
        </html>
        """;
}
