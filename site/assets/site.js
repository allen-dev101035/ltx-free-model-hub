const releaseUrl = "https://github.com/allen-dev101035/ltx-free-model-hub/releases/latest";
const assetUrl = `${releaseUrl}/download/LfmhUi-win-x64.zip`;

document.querySelectorAll("[data-download]").forEach((link) => {
  link.href = assetUrl;
});

document.querySelectorAll("[data-release]").forEach(async (element) => {
  try {
    const response = await fetch("https://api.github.com/repos/allen-dev101035/ltx-free-model-hub/releases/latest");
    if (!response.ok) return;
    const release = await response.json();
    element.textContent = release.tag_name;
  } catch {
    // Keep the useful "Latest stable" fallback when the API is unavailable.
  }
});
