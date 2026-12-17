export default function (view) {
  view.addEventListener("viewshow", () => import(
    window.ApiClient.getUrl("web/ConfigurationPage", {
      name: "Xtream.js",
    })
  ).then((Xtream) => Xtream.default
  ).then((Xtream) => {
    const pluginId = Xtream.pluginConfig.UniqueId;
    Xtream.setTabs(0);

    Dashboard.showLoadingMsg();
    ApiClient.getPluginConfiguration(pluginId).then(function (config) {
      view.querySelector('#BaseUrl').value = config.BaseUrl;
      view.querySelector('#Username').value = config.Username;
      view.querySelector('#Password').value = config.Password;
      view.querySelector('#RequestTimeout').value = config.RequestTimeout ?? 90;
      view.querySelector('#MaxConcurrentStreams').value = config.MaxConcurrentStreams ?? 0;
      view.querySelector('#UserAgent').value = config.UserAgent;
      view.querySelector('#UseWarp').checked = config.UseWarp ?? false;
      Dashboard.hideLoadingMsg();
    });

    const reloadStatus = () => {
      const status = view.querySelector("#ProviderStatus");
      const expiry = view.querySelector("#ProviderExpiry");
      const cons = view.querySelector("#ProviderConnections");
      const maxCons = view.querySelector("#ProviderMaxConnections");
      const time = view.querySelector("#ProviderTime");
      const timezone = view.querySelector("#ProviderTimezone");
      const mpegTs = view.querySelector("#ProviderMpegTs");

      Xtream.fetchJson('Xtream/TestProvider').then(response => {
        status.innerText = response.Status;
        expiry.innerText = response.ExpiryDate;
        cons.innerText = response.ActiveConnections;
        maxCons.innerText = response.MaxConnections;
        time.innerText = response.ServerTime;
        timezone.innerText = response.ServerTimezone;
        mpegTs.innerText = response.SupportsMpegTs;
      }).catch((_) => {
        status.innerText = "Failed. Check server logs.";
        expiry.innerText = "";
        cons.innerText = "";
        maxCons.innerText = "";
        time.innerText = "";
        timezone.innerText = "";
        mpegTs.innerText = "";
      });
    };
    reloadStatus();

    const reloadWarpStatus = () => {
      Xtream.fetchJson('Xtream/WarpStatus').then(response => {
        view.querySelector('#WarpState').innerText = response.State;
        view.querySelector('#WarpMode').innerText = response.Mode || '-';
        view.querySelector('#WarpMessage').innerText = response.Message || '';
      }).catch((_) => {
        view.querySelector('#WarpState').innerText = 'Unavailable';
        view.querySelector('#WarpMode').innerText = '';
        view.querySelector('#WarpMessage').innerText = '';
      });
    };
    reloadWarpStatus();
    if (window.xtreamWarpTimer) {
      clearInterval(window.xtreamWarpTimer);
    }
    window.xtreamWarpTimer = setInterval(reloadWarpStatus, 5000);

    // viewshow fires on every visit; assigning replaces the previous handlers.
    view.querySelector('#UserAgentFromBrowser').onclick = (e) => {
      e.preventDefault();
      view.querySelector('#UserAgent').value = navigator.userAgent;
    };

    view.querySelector('#XtreamCredentialsForm').onsubmit = (e) => {
      Dashboard.showLoadingMsg();

      ApiClient.getPluginConfiguration(pluginId).then((config) => {
        config.BaseUrl = view.querySelector('#BaseUrl').value;
        config.Username = view.querySelector('#Username').value;
        config.Password = view.querySelector('#Password').value;
        const requestTimeout = parseInt(view.querySelector('#RequestTimeout').value, 10);
        config.RequestTimeout = Number.isNaN(requestTimeout) ? 90 : Math.min(300, Math.max(10, requestTimeout));
        const maxConcurrentStreams = parseInt(view.querySelector('#MaxConcurrentStreams').value, 10);
        config.MaxConcurrentStreams = Number.isNaN(maxConcurrentStreams) ? 0 : Math.min(1000, Math.max(0, maxConcurrentStreams));
        config.UserAgent = view.querySelector('#UserAgent').value;
        config.UseWarp = view.querySelector('#UseWarp').checked;
        ApiClient.updatePluginConfiguration(pluginId, config).then((result) => {
          reloadStatus();
          reloadWarpStatus();
          Dashboard.processPluginConfigurationUpdateResult(result);
        });
      });

      e.preventDefault();
      return false;
    };
  }));

  view.addEventListener("viewhide", () => {
    if (window.xtreamWarpTimer) {
      clearInterval(window.xtreamWarpTimer);
      window.xtreamWarpTimer = null;
    }
  });
}
