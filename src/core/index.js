const { WeatherService } = require('./service');
const { fuse, fuseNumber } = require('./fusion/fuse');
const openmeteo = require('./providers/openmeteo');
const qweather = require('./providers/qweather');
const geocode = require('./geo/geocode');

module.exports = { WeatherService, fuse, fuseNumber, openmeteo, qweather, geocode };
