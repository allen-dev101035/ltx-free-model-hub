const releaseUrl = "https://github.com/allen-dev101035/ltx-free-model-hub/releases/latest";
const releaseApiUrl = "https://api.github.com/repos/allen-dev101035/ltx-free-model-hub/releases/latest";
const assetUrl = `${releaseUrl}/download/LfmhUi-win-x64.zip`;

document.querySelectorAll("[data-download]").forEach((link) => {
  link.href = assetUrl;
});

document.querySelectorAll("[data-release]").forEach(async (element) => {
  try {
    const response = await fetch(`${releaseApiUrl}?_=${Date.now()}`, { cache: "no-store" });
    if (!response.ok) return;
    const release = await response.json();
    element.textContent = release.tag_name;
  } catch {
    // Keep the Chinese fallback label when the release API is unavailable.
  }
});
