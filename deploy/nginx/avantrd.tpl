#=========================================================================#
# AvantRD - nginx proxy to ASP.NET Core (Kestrel on 127.0.0.1:5050)        #
# HestiaCP proxy template - select it only for your AvantRD domain.       #
#=========================================================================#

server {
	listen      %ip%:%proxy_port%;
	server_name %domain_idn% %alias_idn%;
	error_log   /var/log/%web_system%/domains/%domain%.error.log error;

	include %home%/%user%/conf/web/%domain%/nginx.forcessl.conf*;

	location ~ /\.(?!well-known\/|file) {
		deny all;
		return 404;
	}

	location / {
		proxy_pass         http://127.0.0.1:5050;
		proxy_http_version 1.1;
		proxy_set_header   Host $host;
		proxy_set_header   X-Forwarded-For $proxy_add_x_forwarded_for;
		proxy_set_header   X-Forwarded-Proto $scheme;
		proxy_set_header   Upgrade $http_upgrade;
		proxy_set_header   Connection "upgrade";
		proxy_read_timeout 120s;
	}

	include %home%/%user%/conf/web/%domain%/nginx.conf_*;
}
