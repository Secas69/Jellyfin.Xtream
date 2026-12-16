export default function (view) {
  const createChannelRow = (channel, overrides) => {
    const tr = document.createElement('tr');
    tr.dataset['channelId'] = channel.Id;

    let td = document.createElement('td');
    const number = document.createElement('input');
    number.type = 'number';
    number.setAttribute('is', 'emby-input');
    number.placeholder = channel.Number;
    number.value = overrides.Number ?? '';
    number.onchange = () => number.value ?
      overrides.Number = parseInt(number.value) :
      delete overrides.Number;
    td.appendChild(number);
    tr.appendChild(td);

    td = document.createElement('td');
    const name = document.createElement('input');
    name.type = 'text';
    name.setAttribute('is', 'emby-input');
    name.placeholder = channel.Name;
    name.value = overrides.Name ?? '';
    name.onchange = () => name.value ?
      overrides.Name = name.value :
      delete overrides.Name;
    td.appendChild(name);
    tr.appendChild(td);

    td = document.createElement('td');
    const image = document.createElement('input');
    image.type = 'text';
    image.setAttribute('is', 'emby-input');
    image.placeholder = channel.LogoUrl;
    image.value = overrides.LogoUrl ?? '';
    image.onchange = () => image.value ?
      overrides.LogoUrl = image.value :
      delete overrides.LogoUrl;
    td.appendChild(image);
    tr.appendChild(td);

    // Per-channel guide time shift (upstream #217), stored as EpgShiftMinutes.
    td = document.createElement('td');
    const shiftTotal = overrides.EpgShiftMinutes ?? 0;
    const shiftHours = document.createElement('input');
    shiftHours.type = 'number';
    shiftHours.setAttribute('is', 'emby-input');
    shiftHours.min = '-24';
    shiftHours.max = '24';
    shiftHours.step = '1';
    shiftHours.placeholder = 'h';
    shiftHours.title = 'Guide shift, hours (negative = earlier)';
    shiftHours.value = shiftTotal ? Math.trunc(shiftTotal / 60) : '';
    const shiftMinutes = document.createElement('input');
    shiftMinutes.type = 'number';
    shiftMinutes.setAttribute('is', 'emby-input');
    shiftMinutes.min = '-59';
    shiftMinutes.max = '59';
    shiftMinutes.step = '1';
    shiftMinutes.placeholder = 'min';
    shiftMinutes.title = 'Guide shift, minutes';
    shiftMinutes.value = shiftTotal % 60 ? shiftTotal % 60 : '';
    const updateShift = () => {
      const hours = parseInt(shiftHours.value, 10) || 0;
      const minutes = parseInt(shiftMinutes.value, 10) || 0;
      // The sign of the hours applies to the minutes too: -1 h 30 min means -90 minutes.
      const raw = hours !== 0 ? hours * 60 + Math.sign(hours) * Math.abs(minutes) : minutes;
      const total = Math.max(-1440, Math.min(1440, raw));
      if (total) {
        overrides.EpgShiftMinutes = total;
      } else {
        delete overrides.EpgShiftMinutes;
      }
      // Show the normalized value so the fields match what is stored.
      shiftHours.value = total ? Math.trunc(total / 60) : '';
      shiftMinutes.value = total % 60 ? total % 60 : '';
    };
    shiftHours.onchange = updateShift;
    shiftMinutes.onchange = updateShift;
    td.appendChild(shiftHours);
    td.appendChild(shiftMinutes);
    tr.appendChild(td);

    return tr;
  };

  view.addEventListener("viewshow", () => import(
    ApiClient.getUrl("web/ConfigurationPage", {
      name: "Xtream.js",
    })
  ).then((Xtream) => Xtream.default
  ).then((Xtream) => {
    const pluginId = Xtream.pluginConfig.UniqueId;
    Xtream.setTabs(2);

    const getConfig = ApiClient.getPluginConfiguration(pluginId);
    const table = view.querySelector('#LiveChannels');
    table.innerHTML = '';
    Dashboard.showLoadingMsg();
    Promise.all([
      getConfig.then((config) => config.LiveTvOverrides),
      Xtream.fetchJson('Xtream/LiveTv'),
    ]).then(([data, channels]) => {
      for (const channel of channels) {
        data[channel.Id] ??= {};
        const row = createChannelRow(channel, data[channel.Id]);
        table.appendChild(row);
      }
      Dashboard.hideLoadingMsg();

      // viewshow fires on every visit; assigning replaces the previous handler.
      view.querySelector('#XtreamLiveOverridesForm').onsubmit = (e) => {
        Dashboard.showLoadingMsg();

        ApiClient.getPluginConfiguration(pluginId).then((config) => {
          config.LiveTvOverrides = Xtream.filter(
            data,
            overrides => Object.keys(overrides).length > 0
          );
          ApiClient.updatePluginConfiguration(pluginId, config).then((result) => {
            Dashboard.processPluginConfigurationUpdateResult(result);
          });
        });

        e.preventDefault();
        return false;
      };
    });
  }));
}