const path = require('path');
const webpack = require('webpack');
const removeEmptyScriptsPlugin = require('webpack-remove-empty-scripts');

module.exports = {
    devtool: 'source-map',
    entry: {
        css: path.resolve(__dirname, './styles/main.css'),
        js: path.resolve(__dirname, './scripts/main.ts'),
    },
    mode: 'production',
    module: {
        rules: [
            {
                test: /\.tsx?$/,
                use: 'ts-loader',
                exclude: /node_modules/,
            },
        ],
    },
    optimization: {
        minimize: true,
    },
    output: {
        cssFilename: '[name]/main.css',
        filename: '[name]/main.js',
        path: path.resolve(__dirname, 'wwwroot', 'static'),
    },
    performance: {
        maxAssetSize: 512 * 1024,
        maxEntrypointSize: 512 * 1024,
    },
    plugins: [
        new removeEmptyScriptsPlugin(),
        new webpack.ContextReplacementPlugin(/moment[/\\]locale$/, /en-gb/),
    ],
    resolve: {
        extensions: ['.css', '.tsx', '.ts', '.js'],
    },
};
