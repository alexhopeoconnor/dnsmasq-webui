FROM nginx:1.27-alpine

RUN mkdir -p /etc/nginx/fault.d
COPY testdata/browser-proxy/default.conf /etc/nginx/conf.d/default.conf
COPY testdata/browser-proxy/.htpasswd /etc/nginx/.htpasswd
COPY testdata/browser-proxy/fault-status.conf /opt/fault-status.conf
RUN chmod 0644 /etc/nginx/conf.d/default.conf /etc/nginx/.htpasswd /opt/fault-status.conf
